---
knowledge_id: "operations.camera"
knowledge_type: "topic"
status: "current"
summary: "本地与服务相机控制、电机连接与位置回读、电机位模板、曝光与对焦、预览和采集结果。说明会话占用、超时及帧寿命。"
aliases: ["CamMotorNode", "本地电机", "自动聚焦模板", "相机联动", "BV/LV本地转发", "CV本地转发", "CVCameraNode", "LVCameraNode", "使用本地相机", "本地相机优先", "相机拍图", "相机服务", "手动采集成功流程失败", "采集超时", "无文件预览", "本地相机管理", "本地相机取图", "视频模式", "相机结果查询", "是否重启服务", "CameraLog", "DeviceCamera", "MQTTCamera", "DisplayCamera", "ViewCamera", "CameraLocalWindow", "LocalCameraNode", "LocalCameraSession", "LocalFrameFileService", "SaveFiles", "AutoRefreshView", "本地相机尚未打开", "LocalFlowFrame", "LocalFlowFrameLease", "LocalFlowFrameRuntime", "SetCurrentFrame", "TryAcquireCurrentFrame", "FlowRuntimeResources", "本地帧租约", "流程帧内存", "SaveFiles=false", "CIE重新分配", "CameraFocusFrameProcessor", "CameraRealtimeFramePipeline", "海康取图测试", "HikCaptureBenchmark", "电机位模板", "电机连接状态", "连接后读取电机位置", "绝对位置"]
code_paths: ["Engine/ColorVision.Engine/Services/Devices/Camera/Local","Engine/ColorVision.Engine/FlowProcessing/Nodes/Compatibility/Camera/LVCameraNode.cs","Engine/ColorVision.Engine/FlowProcessing/Nodes/Compatibility/Camera/CVCameraNode.cs","Engine/ColorVision.Engine/Services/Devices/Camera/DeviceCamera.Local.cs","Engine/ColorVision.Engine/Services/Devices/Camera/DeviceCamera.Commands.cs","Engine/ColorVision.Engine/Services/Devices/Camera/DeviceCamera.cs","Engine/ColorVision.Engine/Services/Devices/Camera/MQTTCamera.cs","Engine/ColorVision.Engine/Services/Devices/Camera/DisplayCamera.xaml.cs","Engine/ColorVision.Engine/Services/Devices/Camera/Views/ViewCamera.xaml.cs","Engine/ColorVision.Engine/Services/Devices/Camera/Video/CameraRealtimeFramePipeline.cs","Engine/ColorVision.Engine/Services/Devices/Camera/Video/CameraFocusFrameProcessor.cs","Engine/ColorVision.Engine/FlowProcessing/Nodes/LocalCameraNode.cs","Engine/ColorVision.Engine/Services/PhyCameras/PhyCamera.cs","Engine/ColorVision.Engine/Services/Devices/Camera/DisplayCamera.xaml","Engine/ColorVision.Engine/Services/Devices/Camera/CameraLocalWindow.xaml","Engine/ColorVision.Engine/Services/Devices/Camera/CameraLocalWindow.xaml.cs","Engine/ColorVision.Engine/Services/Devices/Camera/Views/ViewCamera.xaml","Engine/ColorVision.Engine/Services/Devices/Camera/Views/ViewCameraConfig.cs","Engine/ColorVision.Engine/Abstractions/ViewConfigBase.cs","Engine/ColorVision.Engine/FlowProcessing/Runtime/DisplayFlow.xaml.cs","Engine/FlowEngineLib/Base/FlowRuntimeResources.cs","Engine/FlowEngineLib/Base/CVStartCFC.cs","Engine/ColorVision.Engine/FlowProcessing/Nodes/LocalCalibrationNode.cs","UI/ColorVision.ImageEditor/Realtime/RealtimeFramePresenter.cs","UI/ColorVision.ImageEditor/Presentation/ImageStreamPresentation.cs","Engine/ColorVision.Engine/Services/Devices/Camera/Diagnostics","Engine/ColorVision.Engine/FlowProcessing/Nodes/Compatibility/Camera/CamMotorNode.cs","Engine/ColorVision.Engine/Services/Devices/Camera/Controls/CameraCaptureControl.xaml","Engine/ColorVision.Engine/Services/Devices/Camera/Controls/CameraCaptureControl.xaml.cs","Engine/ColorVision.Engine/Services/Devices/Camera/Controls/CameraActionsControl.xaml","Engine/ColorVision.Engine/Services/Devices/Camera/Controls/CameraPanelState.cs","Engine/ColorVision.Engine/Services/Devices/Camera/DeviceCamera.VidMotorSettings.cs","Engine/ColorVision.Engine/Services/Devices/Camera/DisplayCamera.MotorTravel.cs","Engine/ColorVision.Engine/PropertyEditor/CamMotorCommandPropertiesEditor.cs","Engine/ColorVision.Engine/Services/PhyCameras/Configs/MotorConfig.cs"]
related: ["engine.devices", "operations.device-configuration", "operations.physical-camera", "operations.camera-configuration", "engine.camera-preview-plan", "ui.image-editor-context", "operations.focus-analysis"]
---

# 相机服务、采集与结果视图

本页说明如何使用远程相机、本地相机管理和流程取图节点，以及怎样判断采集完成、查找结果和处理无图问题。物理发现、许可证和资源导入见[物理相机管理](./camera-management.md)，参数来源及覆盖顺序见[相机配置](./camera-configuration.md)。字段默认值、调用顺序和异常分支以映射源码为准，本页只保留操作语义、兼容承诺和排障判断。

这些采集入口会访问硬件。自动曝光、ND/滤轮切换、对焦和电机移动还会改变设备状态，应在已授权的设备与操作范围内使用。

## 选择采集入口

| 入口 | 执行方式与结果 |
| --- | --- |
| 相机控制面板的“连接”“取图” | 显示配置决定下次打开的后端；取图跟随当前实际打开的会话，本地取图直接预览内存图，默认保存图像和结果记录 |
| 设备右键菜单 `Local`，或本地相机节点的“相机管理” | 打开 `CameraLocalWindow` 本地相机管理；在本进程连接、测量，并直接显示内存图像 |
| 相机控制面板的“开始预览” | 本地后端复用 `LocalCameraSession` 打开 Live/8-bit 预览；服务后端须先断开服务相机，再使用独立本地视频句柄 |
| 流程节点“本地相机取图” | `LocalCameraNode` 取得本地测量帧，保存结果主记录，再交给流程下游 |
| 流程节点“L/BV相机”与“CV相机” | `LVCameraNode` / `CVCameraNode` 复用当前打开的本地会话；相机关闭且启用“使用本地相机”时先自动打开本地测量会话，再取图；服务已占用或未启用本地偏好时保留服务请求 |
| 相机属性 → 校准与校正 → 用户校正 | 带入当前相机，选择最近拍摄图像、导入文件或取图后进行单点 / RGBW 修正；见[用户校正](./calibration.md#四色校正采集) |
| 设备结果视图 | `ViewCamera` 展示结果记录；已生成预览快照的最新本地结果优先使用该快照，其它记录按 `FileUrl` 打开文件 |

## 本地与服务后端

### 后端选择与占用

在相机属性的 **修改配置 → 设备与连接** 中，**物理相机Code** 紧接在 **界面展示名称** 下方。本机偏好和设备连接字段在同一组，点击 **确定** 后按相机保存本机偏好。新配置和缺少 `DisplayCameraConfig.UseLocalCamera` 的旧配置默认使用本地相机，已有选择继续生效。只修改本地偏好无需重启服务，偏好决定**下次打开**的后端。已打开、取图或关闭中的会话继续使用实际后端。主面板“连接”进入测量模式，视频由视频按钮开启。

修改相机型号或成像模式（例如海康相机的 BV 与 LV）后，关闭并重新连接本地相机，新配置才可用于测量或预览。

本地会话不发布 MQTT 相机指令，仍保留 `MsgRecord` 成功/失败通知。服务已打开或正在操作时不能创建本地会话；曾观察到服务占用后，即使服务离线/未知也须收到 `Closed` 才视为释放。可以先选好本地偏好，用“断开”关闭服务会话，再重新打开。应用内同 CameraCode/CameraID 的其它逻辑相机和独立视频也参与占用检查；外部进程的并发打开仍依赖 SDK 独占保护。

本地实际打开后，`DService.DeviceStatus` 显示本地状态，服务心跳不能把本地会话覆盖成离线；关闭后恢复逻辑服务状态。通过 Local 窗口或节点显式打开的会话即使开关关闭也归当前设备所有，主面板可取图、自动曝光并关闭它。

本地打开时比较关联物理相机许可证的 `ExpiryDate` 与本机时间（不解码载荷、不新增签名校验）；缺失或已到期则提示许可证问题并关闭本地相机。“实验功能”（`ExperimentalFeaturesConfig.IsEnabled`，默认关闭）开启时跳过这项应用侧检查，原生 SDK 自身的许可校验不受影响。只在新打开本地相机时判断，复用会话和模式切换不检查；服务端打开路径不变。

### 相机身份

已绑定设备以物理配置的 `CameraID` 为准。旧配置只把 ID 存在逻辑设备时，关联阶段先校验完整 `MD5(CameraID)` 与物理 Code，匹配才补齐物理 ID；已有正确物理 ID 不被逻辑字段覆盖。没有可迁移 ID 时，本地连接按型号搜索，只选唯一完整 MD5 匹配项；无绑定且空 ID 只发现一台时自动选择；未发现或无法唯一匹配时明确提示，**不连接其他相机**。服务连接不会代替远程主机搜索本机硬件。

每次新建本地连接成功或发送服务打开请求前，按最新配置保存物理 ID 并同步逻辑镜像，只写身份字段，不重置其它参数或重启服务；保存失败记录日志并在下次连接重试。当前连接与物理身份不一致时，须先关闭再连接。

### 打开失败的诊断

打开失败会在现有提示中返回目标 ID、失败步骤和原始错误码。常规 `CM_Open` 失败后按当前型号重新检测一次，区分未发现设备（含 `CV_ERR_CAM_SCAN (-10005)`）、指定 ID 不在检测列表、目标仍可检测到、重新检测也失败。目标仍可检测到时应结合底层错误排查连接和其它程序或服务占用。不会自动换绑。

**自动适配相机 IP** 无需配置开关。仅在本地海康 MVS 直连 GigE（`HK_USB`）打开目标相机返回 `MV_E_NETER (0x80000206)` 且确认网段不匹配时提示，包含启动自动连接和本地视频。正常连接、纯搜索、USB、采集卡、旧取图路径和远程相机服务均不触发改址。

程序按 MVS 返回的网口匹配本机以太网 IPv4，在私有网段或链路本地网段优先沿用相机 IP 末段，排除本机、网关、已发现相机和有 ARP 响应的地址。**先显示相机 IP、网卡 IP、建议的新地址及掩码，只有选“是”才改址**。选“否”、关闭对话框或无法确认时不修改。自动流程按需连接时不等待弹窗，请先在相机面板连接并确认地址。确认后重新检查地址、相机和网卡，若有冲突或身份不唯一则停止，不另选地址。

Force IP 设置目标相机的当前地址及对应掩码，网关传零，不切换静态 IP 模式，不修改电脑网络。相机断电后的地址以其自身配置为准。重新枚举确认序列号、MAC、地址和网口后仅重试一次。现场可在应用日志查找 `[HikCameraIp]`，核对 `ForceIp`、`verified` 和 `CM_Open retry=1`，再实际取图确认。ARP 无响应不能排除离线设备将来使用该地址。

### 海康 MVS 后端

对 `HK_USB` / `HK_CARD` 的 BV/LV/LVTOBV 本地会话，“海康使用新取图”（`DisplayCameraConfig.UseHikMvs`，默认开启，缺字段视为开启）选择 MVS，关闭则使用旧 SCGDCamLayer；CV 滤轮模式和其它型号保持原路径。**修改配置 → 设备与连接** 提供 MVS 拍照插值质量，**本地相机管理** 提供海康取图路径和输出通道顺序。MVS 相关偏好在下一次实际打开前下发，已打开的连接继续使用本次参数。

`HK_USB` / `HK_CARD` 走旧 SCGDCamLayer 时，程序先解除已有裁剪偏移再读取全幅上限。`[LegacyHikROI]` 日志记录全幅尺寸、请求 ROI 和实际生效的 ROI，可用于核对设备对齐及裁剪后重开全幅的结果。

| 设置 | 默认 | 含义 |
| --- | --- | --- |
| `HikCaptureBayerMode` | `4 - 最优` | 0–3 使用海康 SDK 的对应档位，4 和 5 为自研插值。升级后从新字段读取，只有旧 `HikBayerQuality` 的配置使用新默认。视频固定使用海康 2 档 |
| `HikOutputBgr` | 开启（缺字段同样开启） | 按 BGR 顺序输出以匹配旧后端和现有校正；关闭仅供对照，此时 BGR 校正模板的结果不能作为正常生产测量 |

MVS 拍照使用单帧软件触发、视频使用连续采集，打开时设置并读回，关闭或失败时恢复原参数，无需先在海康客户端设置 Trigger。MVS 只提供普通拍照和视频，快速/快速扩展选项禁用。

LV 优先选用原生 Mono8/Mono16。单色相机缺少 Mono16 时，可将 Mono10/12/14（含支持的 Packed 格式）解包并左对齐到 16 位输出，保留有效位数。彩色相机在 LV 使用 Bayer8/Bayer16 原始单通道数据，须使用对应校正。MVS 16 位彩色测量会先尝试启用相机支持的 16 位 ADC，再按相机实际可用的像素格式优先选择同相位 Bayer16。若仍缺少 Bayer16，可选用相机列出或当前启用的同相位非打包 Bayer12，保留全部 12 位有效数据并输出 16 位 RGB/BGR。没有可用格式时，连接返回错误。

- **4 - 最优** 以海康 SDK 2 档作为原生 BayerRG16 转 BGR16 的拍照基准，校验通过后启用自研 Q2。其他彩色格式使用 SDK 3 档。全幅与 ROI 均按输入格式选择。
- **5 - 最优+** 以海康 SDK 3 档作为拍照基准。GigE `MV-CH610-10TC-TF` 使用原生 BayerRG16 拍摄 `9568 × 6380` 零偏移全幅、输出 BGR16 并通过校验时使用自研优化，其余情况交付 SDK 3 档。

支持 AVX2 的电脑上，软件触发的紧凑 BayerRG16 图像可启用自研 2 档。图宽至少 32 像素且为 16 的倍数，图高至少 4 像素且为偶数。首次用合成图和同帧实拍验证，交付 SDK 参考图。

同一 Windows 用户重新打开相机或重启程序后，设备、固件、转换组件和图像尺寸匹配时，首帧即可使用 `Route=CustomQ2BGR16`。换曝光或画面继续使用已通过的算法。

自研转换执行失败时撤销该路径的通过记录，并用同一 RAW 回退 SDK。新分配的大输出缓冲在触发后准备，`PrepareOutputMs` 已包含在 `WaitMs` 中。

现场对照时保持曝光、增益、ROI、平均次数、校正、翻转及保存设置一致。`HikMvsCapture` 的 `RequestedBayerQuality` 为配置档位，`BayerQuality` 为实际 SDK 档位。分别查看首帧校验时间 `QualificationMs`、后续帧的 `Route`、`ConvertMs` 和结果表用时。

命令行可用 `HikBayerCompare.exe --benchmark-custom-q2 --raw frame.bayer16.raw` 对比全幅 SDK 2 档与自研 Q2。构建需使用相机 DLL 的同版原生源码。

**SDK 2 档插值线程调优。** `Test/HikBayerCompare/Optimize-Q2Threads.ps1` 使用运行库副本测速，支持 `-Raw` 并输出 `results.json`。前提为 x64 MVS 和同目录 `Build.ps1` 构建的测试工具。只有 `-Apply` 才会备份并修改共享 SDK 的 `BayerCvtThreadNum`，重启适用程序生效。

### 通道数与滤光轮

测量输出通道数由模式决定：LV 为 1，BV、CV 和 LVTOBV 为 3；旧配置中的不匹配值按模式解释，界面不再提供独立选择。CFW 页仅在 CV 模式显示。

本地 CV 视频只预览和自动曝光当前通道，首次测量才按物理相机（无则逻辑配置）的 CFW 准备滤轮。失败可保留视频重试。改配置后重连，实测三通道。

与光谱仪共用滤轮时，启用本地滤轮，CFW 选 **本地滤轮设备**，绑定同一滤轮，核对通道孔位并开启 **拍照后恢复原孔位**。相机测量时自动连接滤轮，拍后核对光谱位和 ND 档。详见[共用滤轮配置](../../04-api-reference/engine-components/device-service-chain.md)。

关闭相机后，共用滤轮保持连接。若使用串口兼容模式，相机打开失败或断开后串口仍未释放时，重试关闭，待资源释放后再连接。

## 自动曝光

服务相机使用 V1 曝光模板。上方模板配合“自动曝光”按钮，下方选中模板时在取图前先自曝。旧 V2 模板引用须重新选择 V1。

本地相机使用“本机参数”。点击齿轮打开自动曝光表单，应用后按相机保存。取图前自曝在下方选择“本机参数”。表单可将参数保存为本地模板，存入 `%APPDATA%\ColorVision\Config\ColorVision.Local.db`。载入模板后点击应用，将当前参数复制到设备或流程。

本地自动曝光停用同步时将同步频率设为 `-1`。启用同步时，一个周期须小于或等于最大曝光时间。例如 50 Hz 对应 20 ms，最大曝光至少设为 20 ms。

本地独立“自动曝光”在测量模式下回填曝光、饱和度和显示配置，并显示达标帧，且**不保存图像、不写结果记录**，不受“本地取图保存文件”控制。失败或到达曝光边界未达标时提示具体错误，不替换当前图。CV 自动曝光按 X/Y/Z 返回。本地 CV 取图与自动曝光共用滤轮孔位配置，缺少或重复任一 X、Y、Z 通道时拒绝采集。

主面板本地取图会拒绝自动曝光联动 ND，并隐藏 ND 手动控制。校正模板关联的校正组仍覆盖增益（见[本地视频与实时伪彩](#本地视频与实时伪彩)中的增益优先级）。

## 电机与自动对焦

本地连接按物理相机配置打开电机，未绑定时用逻辑配置。串口独占，改配置须重连。电机连接失败时，启用 `IsCameraLinkage` 会回滚相机打开，资源未释放须先关闭再重连。未启用仍可取图，操作电机时报告原始错误。

相机面板和本地相机管理不显示电机连接状态行。手动打开时，电机连接或首次读取位置失败会弹窗提示。连接时只读一次位置，不回零、不移动。读失败显示“—”，可点 **读取** 重试。VID 保留实际读数，即使超出配置行程也不标红。

本地 `VID_SERIAL` 沿用驱动器速度。连接后点 **设置** 读运行、回零速度及加减速度。下发前检查变化，写后逐项读回，成功无需重连。勾选 **同时保存到数据库** 才更新相机配置。`[VidMotorSpeed]` 按 `Id` 记录读写值、结果、时间和耗时。

本地拍照和视频支持移动、回零、读位置、调光圈和对焦。服务相机隐藏电机区。步长取正整数，左减右加。`VID.IsUseVID=true` 时浮窗显示电机位及 VID，换算同服务端 `CalDistanceExV4`，文件无效或结果非有限时报错。

本地面板对焦成功后，点 **存为模板** 命名保存电机位。优先存“对焦回读”，无回读时存“对焦目标”。**绝对位置** 下拉框按相机列出数值和名称，保留手输整数和数字收藏。选中后点 **移动** 才执行，模板越界会提示。点 × 删除。

本地 `VID_SERIAL` 视频中长按箭头可在行程内连续移动。**长按速度** 按相机保存，默认 10000，上限为驱动器运行速度。**实时速度** 带方向，读不到显示「—」。

松手、按 Esc、离开箭头、失去鼠标捕获或结束预览时，程序发送减速暂停指令，并读回速度和位置确认停止。替换旧目标并解除暂停后，程序再次检查零速、位置稳定和行程，再恢复驱动器的普通运行速度。日志 `[VidMotorHold]` 分别记录 `HaltAck`、`ZeroSpeed` 和 `ReplaceTarget` 的结果。

停机未获确认时，先在设备侧确认已停，再关闭相机并重开。VID 重连时若驱动器仍暂停，确认零速、位置稳定后用实测停点替换旧目标，驱动器接受后解除暂停，复核零速和位置稳定。停点超出软件行程也可恢复，不移到边界。松手和重连都按驱动器定位容差核对位移，容差不可用或超过行程时须相同。停机、替换目标或恢复使能未确认时继续锁定。速度恢复失败时，核对驱动器速度设置后重启软件。

本地 SV6100 和 VID 串口电机下使能后可手动调焦和读位置，上使能后可软件移动或自动聚焦。

本地移动、步进或按 VID 移动后，读回位置即恢复操作。拍照模式后台取一帧，失败时提示并保留读数。视频模式继续预览。

手动移动仍检查行程。按设备实际行程配置，下限须小于上限，VID 串口电机支持负下限。保存后重连相机。

本地相机启用 VID 后，输入带符号的“目标 VID (mm)”并点“按 VID 移动”。程序按映射文件在电机 `MinPosition` / `MaxPosition` 内反算绝对坐标。多解取最小有效坐标，移动后读回位置和 VID。无解时提示所用区间。

本地对焦用**本机参数**，缺失时首次聚焦复制原选共享模板，保留模板及序号。齿轮可编辑、载入副本或恢复默认。**另存为** 仅存本地模板，**应用到当前相机** 后生效。视频对焦临时切到拍照。

海康 MVS **硬件 ROI 对焦测试** 从 `(0,0,9568,6380)` 切至居中 `2048×2048`，结束或停止后恢复全幅。两次切换后首帧均适应窗口。固定起点和参数可对照切换、移动及评分耗时。

- 按绝对坐标搜索，必要时临时调整软件行程并在结束后恢复。驱动器限位和停机联锁有效。
- “最大差异”正向粗扫后在粗峰±粗步进内正向细扫，跨过粗峰时补拍，不移后续点。细扫独立选峰、全段二次拟合并实拍复核。精定位步进默认联动摆动步长×缩减系数，可改整数或恢复联动。预计点数含补拍。
- “二分”从当前位置局部找峰。“最大值搜索”从较近一端扫描，保持原网格并逐步缩小邻域。
- “最大值搜索”的“粗扫提前停止比例”默认 0（关闭），多峰光路保持关闭。设为 0.3–0.5 时，低于峰值×比例的点须峰前出现、峰后连续出现指定次数（默认 2）才提前停止。
- “微对焦”限于当前位置±初始步长与搜索范围的交集，沿评分上升方向移动，两侧均无改善时缩步。手填精步进不影响微对焦、二分或最大值搜索。
- 总超时填秒（`nTimeout` 毫秒），包含移动、曝光和评价。点“停止对焦”后等当前 SDK 调用返回。
- `VID_SERIAL` 同轮确认到位、误差在容差内且速度为零后成功。同坐标也检查，不重发指令。对焦移动返回 `0` 时在剩余时间内向同一目标重试一次，记录目标和串口，再失败则停止。
- 启动时固定手动曝光、增益、对焦参数和 VID 文件。更改搜索方式或 VID 路径须重连。
- 曲线橙点为选中位置，空心圈为拟合复测分。“×”隐藏，“曲线”恢复。中间帧不保存、不入库，完成后另拍显示。
- 目标在搜索边界（微对焦按本次邻域）时浮窗提示方向，日志记 `SearchBoundary`。恢复预览保留提示，不弹窗、不改结果。
- **修改配置 → 设备与连接** 启用 **使用本地相机** 显示以下设置，关闭后保留。
- **设备自动连接** 开启后，启动时尝试打开空闲的本地相机一次。
- **VID 使用电机到位读数** 默认开启，读取失败则测量失败。关闭时按目标换算。按相机保存，下次对焦生效。
- **拟合评分容差（%）** 仅用于“最大差异”。默认 1，拟合点实拍分达到细扫最高分的 99% 且高于评价值下限即采用。设为 0 时须优于细扫峰。
- **自动保存对焦结果** 按设备和时间归档 `FocusImage.png`、`FocusCurve.png`、`FocusSamples.csv`，隐藏曲线也保存。CSV 按顺序含重复采样。默认目录为“文档/ColorVision/AutoFocus”。

流程 `CamMotorNode` 的 **电机位** 沿用旧“焦距”字段，勾选绝对位置填坐标，否则填偏移量。**自动对焦** 只显示对焦参数，跟随设备或用节点副本，兼容旧模板名。先释放服务占用，本地可自动连接。移动或调光圈前停预览。超时由电机或对焦参数控制。对焦刷新已有画面，显示最佳图并交付位置和评分。

## 使用远程相机取图

1. 在相机控制面板确认设备配置，点击“连接”。成功响应后才切换到已打开状态。
2. 设置曝光等参数，选择校准和自动曝光模板。空模板是有效选择，不等于启用对应功能；缺少选择时按钮直接返回、不发送请求。非空校准模板还要求物理相机、许可证中的校准服务关联和相应资源。
3. 点击“取图”，核对本次命令终态及新增结果。`MQTTCamera` 返回的 `MsgRecord` 只是请求记录，方法返回、按钮恢复或仍显示上一张图都不能作为采集成功依据。

这些发送前检查属于手动按钮路径。服务自动曝光回填要求返回消息匹配 `DeviceCode` 且 `Code == 0`。

自动曝光兼容旧版数组回包及含 `ExpTime`、可选 `NDPort` 的对象回包。界面提示按相机依次显示，曝光、饱和度和 ND 孔位在成功提示前回填。MQTT 继续处理后续回包。设备释放或切入本地控制后，已排队的远程自动曝光结果失效。

### 失败、超时与重启提示

远程连接、断开、取图和读取 ND 的失败提示与自动曝光提示按相机依次显示。提示打开时，MQTT 可以继续处理后续回包。取图失败后的历史和超时回查在后台读取，仍沿用历史列表的结果数和排序设置。历史回填仅应用于仍存活且允许显示的当前视图，读取期间选中其他结果或列表已更新时保留当前画面和列表。

手动取图和旧 Flow 的普通 `GetData` 收到与原请求匹配的成功回执后，才会按正数 `MasterId` 通知相机视图。视图使用请求时的设备、服务和已验证数据库连接，按通知顺序读取结果。连接切换后，旧请求的迟到结果和自动历史回填失效。新库的有效结果可显示，即使 ID 和文件路径与旧结果相同。本地直接交付的图像和已绑定数据库的本地结果也可显示。

POI 和键盘 POI 编辑器的“拍照”使用原请求的数据库读取背景图。切库、关闭编辑器、手动换图或发起下一次拍照后，旧请求停止更新背景。

命令超时会显示“尚未确认本次取图结果”。视图可从原数据库刷新历史，列表中的其他采集记录不参与本次取图的成败判断。收到匹配的失败回执时，面板显示服务错误，并提供需确认的重启服务入口。

取图失败后的“是否重启服务？”调用 `DisplayFlow.RestartColorVisionServicesAsync`，依次停止再启动 `RegistrationCenterService`、`CVMainService_x64`、`CVMainService_dev`，会影响共用这些服务的其它设备。某步失败会中断后续步骤，没有整体回滚，结束也不保证注册中心已重连；确认后仍应检查服务与设备状态，该操作不会自动重新取图。

## 使用本地相机管理

1. 在逻辑相机右键菜单选择 `Local`，或在“本地相机取图”节点选择“相机管理”。
2. 在未连接状态选择采集模式和位深，点击“连接”。相机 ID 为空时按[相机身份](#相机身份)规则自动选择；多台或绑定不匹配时先刷新并手动选择。窗口与同一设备的流程节点共用 `LocalCameraSession`。连接后可直接切换采集模式；相机 ID、型号和拍照位深修改须先关闭。
3. 设置曝光、增益、平均次数和校正模板，按需勾选“保存文件”，点击“测量”。窗口直接显示内存 RAW（有 CIE 时一并挂载）；该路径不写流程测量主记录，也不发布流程结果通知。

窗口使用 `Device.DisplayConfig`。从节点打开时先应用节点参数，后续修改同步回节点。关闭窗口保存偏好并停止本窗口的预览，**保留共享相机会话**。要断开请点窗口内的“关闭”。测量中不能关窗。预览回调注销失败时保留窗口并报错，可重试关闭。

MVS 相机切换采集模式失败并回到原视频模式时，应用会尝试恢复原预览。相机断开或回调恢复失败时结束预览。

本地取图按校正模板保存的文件引用解析资源，引用丢失或文件未同步会失败，不回退为校正组默认文件。

从流程节点打开相机管理时，若节点保存的校正模板缺失，窗口会显示模板名称并停用“测量”。可选用有效模板，或明确选择 `Empty` 清除节点的校正模板后再测量。

“海康取图测试”下方的[对焦评价分析](./focus-analysis.md)用同一帧比较四种方法。升级本地评分库后须复核模板阈值。

### 海康取图测试

“海康取图测试”（`HK_USB` / `HK_CARD`）使用海康 x64 MVS 运行库和匹配驱动。先停止流程并释放主程序、视频或服务占用的相机，再核对序列号、曝光、增益和质量档后连接。每次“取一张”软触发一次，跳过校正、翻转、存图与数据库。16 位彩色取样优先启用 16 位 ADC 和 Bayer16，必要时使用同相位非打包 Bayer12。测试页的 **5 - 最优+** 使用海康 SDK 3 档参考，正式拍照才会在校验通过后采用自研优化。

- **硬件 ROI 往返测试** 在同一连接上依次拍原画幅、居中硬件 ROI、恢复后的原画幅。日志记录节点范围和步进、帧尺寸、像素格式、载荷和两次切换耗时。停止或出错时尝试恢复，恢复失败则断开连接并报错。
- **取一张并保存原始帧** 输出 `HikRaw_*.zip`。彩色保留插值前的 Bayer 数据及 `metadata.json` 中同帧 SDK RGB16 校验值，单色保留 Mono16。反馈时附上完整 ZIP。诊断日志 `%APPDATA%\ColorVision\Log\HikCaptureTest_*.log` 会随近期反馈收集。测试完先断开诊断连接，再回主程序打开相机。

诊断进程有独立的 SDK、设备连接和计时口径。生产测量与旧 SCGDCamLayer 的等价性需用实际设备核验。

## 主面板本地取图

主面板在命令排队前捕获设备所属的已验证数据库。独立批次（不归档）和测量图像在原库的一次事务中提交，提交后才发布带来源的结果。若取图期间切库，新库的历史列表不会接纳旧库结果。已取到图但落库失败时，回滚批次和图像并报告命令失败，当前帧仍可预览。离线取图可以仅预览，返回的历史 ID 为 `0`。

**本地相机管理**的 **保存文件** 选项（`SaveLocalCaptureFiles`）按相机保存在本机，默认开启（缺字段同样开启）。开启时保存含色度校正参数的 CVRAW。关闭时仍可预览内存图，已绑定数据库时仍保存结果记录。该选项用于主面板、POI、定时本地取图和本地相机管理窗口。流程节点使用节点自己的 `SaveFiles`。

相机卡片和结果详情的初始化边界见[设备详情视图按需初始化](../../04-api-reference/engine-components/device-service-chain.md#设备详情视图按需初始化)。“本地视频有画面”只说明预览路径可用；排查手动取图与流程结果不一致时，先核对实际入口、设备、曝光参数、校准模板和结果文件。

## 流程中的相机节点

### 相机服务节点的本地转发

L/BV、CV 和通用相机保留原流程保存标识，并按会话归属选择后端。已有本地会话时复用，关闭且启用“使用本地相机”时尝试打开本地会话，服务占用时沿用服务。修改偏好在下次打开时生效。本地 Live 先切回拍照；本地失败按节点策略处理，**不补发服务请求**。循环 `.For` 沿用原执行方式。

L/BV 和 CV 本地分支使用节点填写的曝光、增益和平均次数。CV 节点要求设备为 CV 三通道，独立 R/G/B 曝光对应 X/Y/Z，`CV2LVChannel` 须设为 `None`。校正组增益覆盖取图增益。

通用相机本地分支同步保存 CVRAW，曝光、增益和平均次数取自普通相机模板。模板留空时，使用设备当前的采集参数。校正、翻转和所选自动曝光模板仍参与取图。自动曝光联动 ND 以及普通模板内的焦距和光圈设置在本地分支会明确报错，后者可由独立相机电机节点执行。服务分支继续支持自动曝光联动 ND。

相机节点只负责取图及所选校正，本地和服务请求均不带 `POIParam`；旧流程中的 `POITempName`、`POIFilterTempName`、`POIReviseTempName` 被忽略，重新保存后清除。需要测量时在下游连接独立 POI 节点或本地“校正+实时 POI”。

L/BV 和 CV 节点在所选设备走本地取图时显示“保存文件”，设备状态变化后重新打开面板刷新。旧画布缺少该字段时默认保存。本地 CVRAW 的像素与采集、校正信息一同写入文件或缓存。各本地转发节点在写入完成后保存当前流程批次的测量记录并交接内存帧。图像保存失败时不写测量记录，后续落库失败时保留已写图像。

本地分支不启用节点超时，画布“最大超时”只对服务分支生效：原生采集不能即时中断，提前超时会让重启后的流程撞上仍在占用的相机。主动停止流程会取消排队中的取图。若原生采集已经开始，程序等待返回并释放晚到帧，不写结果。转发一个相机节点不代表整个流程可脱离服务运行。

### 本地取图节点

`LocalCameraNode` 按 `DeviceCode` 查找已加载的逻辑相机，使用节点自身参数：

| 参数 | 默认值与约束 |
| --- | --- |
| `ExpTime` | 100 ms，大于 0；三通道共用一个曝光值 |
| `Gain` / `AvgCount` | 0 / 1；增益非负，平均次数至少为 1 |
| `CalibTempName` | 空；非空时须找到该物理相机的校正模板 |
| `AutoConnect` | `true`；未打开时按设备配置连接并按身份规则选择相机，已有 Live 会话自动切换为拍照 |
| `IsAutoExp` / `SaveFiles` | `false` / `true`；关闭保存时只写 CVRAW 缓存，数据库记录仍保留 |
| `FlipMode` | `None` |

右键画布选「相机 → 相机取图」。开启自动曝光后可编辑或载入本地模板，应用后随画布保存。旧画布沿用 `AutoExposureJson`，通用相机仍用 V1 模板。

带电机可启用“取图前聚焦”（微聚焦或全范围）。先自曝（如启用），再聚焦取图。聚焦失败或流程停止即终止取图。

“相机取图”和“电机[相机]”的聚焦参数默认跟随设备。点**应用到节点**保存独立参数。曝光、聚焦均可选**恢复设备参数**后应用。

旧流程仅本地相机自动转换。按原模板名复制到节点，旧取图节点未指定名称时用原序号。保留原聚焦开关和跟随设备设置。相机按名称保存副本，重开原流程优先用副本。指定模板缺失或无效时聚焦前报错。

取图走 RAW 按需色度路径，不生成整幅 CIE/XYZ 内存；需要完整 CIE 的下游接普通本地校正节点并关闭其加速。旧流程中的 `AllowAcceleration`、`SaveAsynchronously` 被忽略。关闭自动连接时须先建立本地会话，否则提示“本地相机尚未打开”。所有本地测量请求由进程级 `CaptureLock` 串行化，**不同设备也不会并行测量**。

节点先写 CVRAW 与色度参数，再保存测量主记录、交接内存帧并发布一次 `ResultMessageBus` 通知。流程停止会取消排队中的取图。原生采集已开始时，程序在返回后释放晚到帧，跳过文件、缓存和测量结果保存。图像或参数保存失败不写主记录；找不到批次或主记录保存失败使节点失败，已写图像保留。`SaveFiles=false` 依赖全局 CVRAW 缓存开启；调用只识别磁盘文件的旧服务时，须开启“保存文件”。仅缓存图像被淘汰后按缺失文件处理。

### 流程帧的寿命与读写限制

`SetCurrentFrame` 把 `LocalFlowFrame` 交给 `FlowRuntimeResources`，更换当前帧不释放旧帧；同一流程多次取图可能同时保留多帧，直到流程在 `DoFinishingCore` 释放资源。不能把“当前帧”理解为全流程只有一个缓冲区。消费者在根引用有效时 `Acquire()`，持有并最终 Dispose `LocalFlowFrameLease`。

下游校正节点对已发布的输入建立独立结果。分支可共享只读 RAW，改写共享像素前会复制。旧租约持有自己的 RAW 和 CIE 缓冲直到释放。预览在租约有效期间读取，向 UI 交付独立的显示数据。完整 CIE 内存可以已经镜像，而同帧 RAW 仍在传感器方向。保存可回放的校正 CVRAW 时，文件像素使用结果方向并记录已应用的镜像，后续空间校正可据此恢复传感器坐标。见[内存预览设计](../../02-developer-guide/engine-development/local-camera-memory-preview.md)。

“本地缓存管理 → 相机取图缓冲”的“启用相机取图缓冲”（`CameraRawBufferCacheConfig.IsEnabled`）默认开启，已保存的设置继续生效。每台相机最多复用一块空闲 RAW 工作内存，例如 9568×6380 三通道 16-bit 约 349 MiB。在用图像独立占用内存。页面可按相机释放空闲缓冲，关闭开关立即释放空闲部分；连续运行可能再次分配缓冲。节点阶段耗时中的 `AllocateRawBuffer` / `ReuseRawBuffer` 区分申请与复用，`ProcessGcPauseMs` 是整个进程的 GC 暂停增量（嵌套阶段不能相加），`ThreadCpuMs` 不含相机 SDK 线程。

### 本地文件保存位置

- 根目录取 `Device.Config.FileServerCfg.DataBasePath`，为空时使用“文档”下的 `ColorVision`。
- 路径为 `<DeviceCode>/Data/yyyy-MM-dd/yyyyMMdd_HHmmss_fff.cvraw`；执行了校正时在扩展名前追加 `_<校正模板名>`，同名才追加 `_2`、`_3`。色度参数保存在 CVRAW 尾部，旧文件名和旧服务 `.cvcie` 保留读取兼容。
- 本地取图节点和 LV、CV、通用相机节点的本地转发先按配置保存 CVRAW，再把图像结果写入本次流程批次所在的数据库。重连后，已开始的流程仍使用原数据库目标，设备视图丢弃来自已退役连接的结果通知和待显示预览。
- 流程关闭结果保存时，图像仍按节点设置写文件或保留在缓存，内存帧继续交给下游节点。

因此应分别确认采集、文件和数据库结果，不能仅凭文件存在判断节点成功。格式见[CVRAW/CVCIE 图像导出](../../04-api-reference/engine-components/cv-image-export.md)。

## 本地视频与实时伪彩

相机关闭时顶部显示“打开”和“视频模式”两个入口。本地相机打开后，“关闭视频”保留会话并恢复取图，“关闭”结束整个会话。服务模式下打开任一模式后只显示“关闭”。预览期间隐藏取图、平均、校正和拍照前的曝光模板。本地相机按物理配置显示电机区，未绑定物理相机时使用逻辑配置。独立视频会话隐藏电机区。“区域”按钮展开 ROI，实时“十字导引”有自己的开关和参数。要调整图像上的参考线，在相机图像窗口打开“图像设置 → 参考线”，编辑并确认。

伪彩色的自动范围默认开启。更改自动范围开关后，设置按相机保存，由主相机图像视图与本地相机管理共用。

本地单张取图期间可点“关闭”。相机会等待当前取图返回后关闭，等待期间拒绝新取图。切换视频须等当前操作结束。

海康 MVS 视频会丢弃坏帧并继续等待有效帧。相机控制面板使用本地会话预览时，长时间收不到新帧会自动重启一次取帧。等待时间随曝光延长。恢复后画面继续更新，仍无新帧时停止预览并在面板提示，可手动重新打开视频。

海康 MVS 三通道视频按会话打开时的 RGB/BGR 设置解释像素。预览和伪彩使用对应的颜色与亮度，清晰度和十字引导也按同一通道顺序读取。

视频浮窗显示最近 30 秒的清晰度趋势，底部显示 FPS 和累计帧数。启用十字引导后还显示中心偏移、距离、角度和 PASS/NG。关闭清晰度仍保留帧统计，隐藏浮窗或自动恢复视频继续累计，手动重开从零开始。

停止或重开会丢弃上一会话的帧和分析结果。切换清晰度算法只丢弃旧清晰度结果。重新预览可能先显示画面，再等待旧计算释放后恢复清晰度。视图保留最后一帧时也不会接收迟到结果。SDK 注销或关闭失败时可重试清理。

预览使用当前 RGB/BGR 通道解释。有效 ROI 的清晰度量测限定在该区域，边缘算子沿用整帧邻域。视频中的测量结果进入历史列表，预览继续播放。

预览曝光和增益在后台串行写入，界面不等待 SDK；界面响应快不代表相机已应用新曝光。MVS 视频的 `fps` 统计进入实时管线的回调频率，与 MVS 工具的相机帧率含义不同；排查显示速度时对照 `HikMvsCapture` 的 `CaptureMode`、`WaitMs` 和 `ConvertMs`，不能仅凭曝光推定。

拍照与预览共用 `FlipMode`：X 对应画面上下翻转，Y 对应左右翻转。旧配置同时保存测量翻转与 `LocalVideoTransform` 时以测量翻转为准。

校正组的固定增益优先于面板增益。校正组固定增益时面板显示组增益并禁止修改，选择“不使用”后恢复编辑。预览增益不改校正组配置。服务独立自动曝光不带增益，沿用相机当前值；服务拍前自曝在设置本次取图增益后执行。

CV 测量显示 R/G/B 三路曝光，视频显示单路曝光；停止预览后的手动、POI 和定时取图按 R/G/B 组装参数，**预览曝光不会覆盖 R 通道**。

“停止预览”保留连接，仅“断开”释放连接。服务模式的独立视频可能重新解析并保存 `CameraID`，停止时关闭独立视频相机后才能连接服务拍照。停止失败不会假装恢复画面。

视频更新预览文档，保留原始帧位深和分辨率。它不会改写测量、采集缓冲或文件。启动视频后清理上一文件的校正和 POI 状态，旧文件的迟到结果不能覆盖新画面。清晰度与十字引导独立处理，单次异常记入日志。实际显示吞吐和缓冲释放按设备与观察窗口判断。 [连续帧显示](../../04-api-reference/ui-components/image-editor-context.md#连续帧显示)

## 查询和显示相机结果

| 操作或设置 | 当前行为 |
| --- | --- |
| 收到新的远程或本地结果通知 | 核对设备和结果来源后插到列表开头 |
| `AutoRefreshView` | 默认 `true`，新结果自动选中并显示；关闭后仍加入记录，但不切换图像（主面板手动取图仍强制显示） |
| “查询” | 查询当前已验证连接的相机结果表并按 ID 降序替换列表。默认取 50 条，`Count <= 0` 时加载全部 |
| “高级查询” | 固定打开时的数据库连接，使用用户条件和数量 |
| `MaxHistoryCount`（实时结果保留上限） | 默认 500，按最小主记录 ID 淘汰；搜索加载可超过上限，之后有实时记录加入时收回到上限 |
| 结果视图设置 | 点击齿轮可修改自动刷新、查询数量和实时结果保留上限。相机视图共用 `ViewCameraConfig` |
| CSV 导出 | 只导出选中的一条记录，自动追加 `.csv` |
| 清空列表或删除选中行 | 只移除视图中的行，不删除数据库记录或图像文件 |

相机详情的结果列表通过「信息」列显示成功或失败消息。实时结果按设备标识筛选，两种历史查询都覆盖该库中的所有相机，CSV 导出保留原有字段，包括 `DeviceCode` 和 `ResultCode`。

图像下方的结果工具栏左侧可收起或展开列表，右侧按查询、导出与管理分组。可通过行右键菜单在新窗口中打开该行的图像。黑白主题都以不同底色区分工具栏、列标题和数据区。

相机主视图和本地管理窗口自动刷新时，空窗口适配图像，已有图像保留缩放和平移，硬件 ROI 对焦切换画幅除外。

流程和本地取图结果按 `FileUrl` 打开 CVRAW，`SaveFiles=false` 从缓存读取。选中记录的图像缺失、损坏或格式不支持时，结果视图清除先前图像并显示本条记录的 ID。迟到的打开错误仅处理仍由该请求占用的视图。没有 CVRAW 路径的手动预览（如独立自动曝光）使用内存快照。RAW 预览只在显示副本中转换格式和方向，不修改源缓冲。

本地取图直接显示内存预览时，图像右键可按 CVRAW 的通道和格式导出本次采集。文件定位和多图浏览器需要本次采集对应的磁盘文件。

有记录但无图时，先检查选中行、`FileUrl` 和文件加载；出现其它相机记录时，核对是否执行过全表查询。设备右键菜单的“相机日志”（`CameraLog`）按实际后端选择：本地会话打开本进程 `cvCamera.dll` 原生日志（目录依次为 `COLORVISION_NATIVE_LOG_DIRECTORY`、主程序日志目录、工作目录 `log`，取最新的 `*_Main_*.log`）；服务模式打开主服务目录的 `CVMainWindowsService_x64_camera*.log`。没有本地日志时不会改开服务日志。

## 设备关联与资源释放

`DeviceCamera` 是逻辑相机：`Config.Code` 是消息中的 `DeviceCode`，`Config.CameraCode` 关联物理相机，`Config.CameraID` 用于打开硬件。`DeviceCamera.Save()` 会重新绑定物理相机、同步参数和 ID，并进入[设备配置持久化与服务重启契约](./configuration.md)；`PhyCamera.SetDeviceCamera` 保存许可证中的 `DevCameraId`，许可证关联了校准设备时还可能请求该校准服务重启。`DeviceCamera.Dispose()` 幂等释放视图、订阅、本地会话、校正缓存和 MQTT 服务。

## 验证范围

在已授权的设备环境核对远程完成消息、校准资源、超时结果归属、句柄互斥、滤光轮和电机通信、驱动回调时序、长时间运行及文件显示。
