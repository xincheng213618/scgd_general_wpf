---
knowledge_id: "engine.native-bindings"
knowledge_type: "reference"
status: "current"
summary: "定位相机、光谱与源表的原生绑定契约、图卡通信路径和内部版交付边界。"
aliases: ["设备SDK入口在哪里","cvColorVision","cvCameraCSLib","CVCommCore","MQTTMessageLib","CVCommCore.dll","MQTTMessageLib.dll"]
code_paths: ["Engine/cvColorVision/README.md","Engine/cvColorVision/Camera","Engine/cvColorVision/CVCommCore","Engine/cvColorVision/MQTTMessageLib","Engine/cvColorVision/Devices/Spectrometer","Engine/cvColorVision/cvColorVision.csproj"]
related: ["engine.index","engine.native-integration","ui.core"]
---

# cvColorVision

`Engine/cvColorVision/` 通过 `DllImport` 向 C# 提供 `cvCamera.dll` 等原生接口。创建相机时，`CM_CreatCameraManagerV1` 接收 `CameraModel` 和 `CameraMode`。使用旧枚举 `cvColorVision.CameraType` 或三参数 `ConfigPhyCamera.ApplyTo` 的插件需按[相机配置](../../01-user-guide/devices/camera-configuration.md)迁移并重新编译。`ColorVision.Engine.dll` 和 `cvColorVision.dll` 应配套更新。

本地相机取图由 `CM_GetFrame` 提供 RAW，校正由 `LocalFrameCalibrationService` 调用本地 `opencv_helper.dll`；POI 的 XYZ、xy/uv、CCT 和主波长测量由 `PoiMeasurementService` 通过 `OpenCVCalibration.M_CalculatePoiBatchV2` 或 RAW 测量入口计算，缓冲寿命由当前帧或 `PoiMeasurementBuffer` 管理。旧句柄式 XYZ 和 `CM_CalculatePoiBatchV1` 已从相机 DLL 退役，旧插件须迁移到本地测量接口并重新编译。

FOV、SFR、畸变、鬼影与清晰度测量使用本地算法。依赖 `FovImgCentre`／`FovImgCentreEX`、`SFRCalculation`、`GhostGlareDectect` 或 `cvCalArticulation` 的旧调用方须迁移后重编译，并核对 DLL 版本和导出序号。旧 Simple 接口已退出 DLL 交付。原生维护分支已移除其实现、声明和构建开关。

旧图像裁剪、全局与按 ID 拟合及五点定位共 7 个 P/Invoke 已移除，配套的原生构建同步退役对应导出。使用这些公开方法的旧插件需要迁移并重新编译。相机自动对焦沿用原生 `DataAnalyzer` 拟合。

## 绑定与交付前提

当前工程目标是 `net10.0-windows7.0`。`cvColorVision.csproj` 从 `DLL/scgd_internal_dll/` 复制和打包供应商 DLL，不在本工程编译这些 native 实现。全部 20 个 DLL 的工程链接、构建/发布输出和 NuGet 包路径统一为 `runtimes/win-x64/native/`，包含 `cvCamera.dll`、CommLibrary、OpenCV 及相机和光谱仪 SDK 的间接依赖。供应商原始输入继续保存在 `DLL/scgd_internal_dll/`。主程序与 PluginKit 的共享文件清单使用相同相对路径，安装工程也须从该目录取文件并安装到对应目录。具体功能还受设备驱动与部署配置约束。校正文件创建由主程序执行，本地校正统一使用 `opencv_helper.dll`；`cvCamera.dll` 继续负责相机等设备接口。

随包 `cvCamera.dll` 的旧独立校正、ND 校正文件、校正文件生成、旧键盘亮度、句柄式 XYZ/POI 及相机灯珠检测导出已退役。原来调用 `CM_InitCalibration`、`CM_LoadItemV1`、`CM_RoutineCalibrationV1` 或 `CM_TransformV1` 的客户端需要迁移到 `opencv_helper.dll` 的本地校正接口。相机取图接口继续提供 RAW，`CM_GetFrame` 最后一个参数保留原布局，占位时传空指针。相机内部 ND 滤轮及校正服务的 MQTT 接口沿用原有契约。

桌面 DLL 已退役独立 `NdCFWPort`、旧光谱 ND 联动、窄字符标定加载、暗表及幅值生成导出。加载原有标定 DAT 使用 `CM_Emission_LoadWavaLengthFileW` 和 `CM_Emission_LoadMagiudeFileW`，亮场和暗场原始样本使用 `CM_Emission_CaptureRaw` 并返回有效点数。光谱滤轮光路、暗校正持久化和幅值生成由 C# 管理。Windows 服务继续使用各自随包交付的原生库。

`SpectrumAdaptiveDarkStore` 按光谱仪 SN 在主程序本地模式和独立 Spectrum 之间共享[校零数据](./spectrum-device.md#快门与校零)。`Load`、`Save` 操作自适应暗表（`CVDARK` 第 1 版），`LoadMeasured`、`SaveMeasured` 操作带校验的实采暗谱（第 2 版，可附带第 1 版暗表）。`ClearAdaptive` 只清暗表，`Clear` 清除两项。`CaptureUntilStopped` 主动停止时返回已完成档，取消则放弃。首末档 `MinimumIntegrationTimeMs` 和 `MaximumIntegrationTimeMs` 均可用，只有一档时须精确匹配，旧版库无法读取单档表。

本地 CV 相机直接绑定滤轮时，先关闭相机串口控制，再用 `CM_SetFilterWheelCallbackV1` 按句柄注册同步回调。目标 -1 表示读位，非负值是从 0 开始的目标孔位，切换后须回读确认。回调通过输出参数返回实际孔位，返回 1 表示成功。回调不得重入相机或同步等待 UI。测量初始化只读位，切换视频保留注册，关闭时用空回调和空上下文注销。旧 SDK 缺少入口时明确提示更新或选择串口兼容模式。

本地 `CM_Emission_GetData` 及对应的 Ex 路径共享标定处理。`SpectrumCalibrationGrid` 在采集前校验 380–780 nm 内且与 0.1 nm 对齐的起止波长。原生返回相应子区间的真实光谱，两端都保留，未使用的容量清零。亮度、峰值等原生指标仍从完整标定光谱计算。无效区间返回 `-3`。服务结果和旧记录仍按各自声明的网格解读。

原生加载器校验成功后才替换当前标定。波长表允许 2–2048 点，转为单精度后须有限且无重合。幅值表要求有限的正曝光和有限的波长、系数。标定测量须使用 4001 点的标准网格，原生加载允许 0.0001 nm 误差以兼容旧文件的单精度波长。短表仍可加载，但不能用于标定测量。无效内容返回 `-13020`，保留该句柄先前加载的对应数据。

`SpectrumMagnitudeFile` 统一读写幅值 DAT。`SpectrumCalibrationFileValidator.ValidateMaguideFile` 是二进制结构预检。编辑时还要求有效积分时间、有限且严格递增的波长、有限系数，允许有符号系数。应用校正还须匹配 380–780 nm、0.1 nm、4001 点的标准网格。生成输出完成后才替换目标，校正另存不能覆盖已有文件。

`CameraNativeLibrary` 依次查找托管程序集和宿主旁的 `runtimes/win-x64/native/`，兼容 RID 发布时的平铺输出。`SetDllDirectoryW` 将实际目录设为进程 DLL 搜索目录，供 SCGDCamLayer 等 SDK 后续按名称加载依赖。宿主在设备运行时须保留该搜索目录，系统和用户 `PATH` 独立。

传感器和图卡通过 Engine 的 `LocalSensorSession`（TCP／串口）或 MQTT 服务通信。图卡的 `CM_StartPG` 等名称是协议命令，由 `LocalPGProtocol` 解析。旧插件若依赖 `cvColorVision.PG`、`PG_Type`、`Communicate_Type`、`SensorComm`、传感器／TCP 服务导出或 `CalGamut`、`GetMAKETYPE`、`XYZ2xyuv`、`CheckLedJudge`，须迁移并重编译。相机继电器的串口函数仅供原生内部调用。

电机控制器 `FOCUS_COMMUN` 与原生及持久化配置共用编号（`VID_SERIAL=0`、`CANON_SERIAL=1`、`NED_SERIAL=2`、`LONGFOOT_SERIAL=3`、`TSM_SERIAL=4`、`SV6100=5`）。本地相机会话用 `CM_InitComEx` 创建电机，首参以 `ref IntPtr` 接收独立电机句柄，返回值为状态码。释放使用 `CM_ShutDown`。托管适配器串行访问原生电机注册表。

`CM_EvaluateFocus(HANDLE, EvaFunc, double&)` 是本地对焦使用的同步单帧评价入口，成功为 1，失败保留采集错误码或返回对应的平台错误；失败不写输出。它只采集 RAW 并调用既有原生清晰度算法，不移动电机、不创建异步线程或保存图像。已通过现有 `CM_AutoFocusCallBackEx` 注册过程预览时，评价成功后同步借出同一 RAW 帧，回调返回后原生帧即释放，不额外取图；失败不发预览。Engine 在回调期间复制为独立显示快照，并在每次评价结束的 finally 中注销回调，委托保活至注销完成；显示错误不跨越原生边界，也不改变有效的清晰度结果。回调为 `int32/StdCall`，像素指针仅在调用期间有效。Live 模式、未打开的相机和未知评价类型会失败。移动、搜索范围、超时和句柄生命周期由 Engine 的本地相机会话管理。`CM_CalcAutoFocus`、`CM_GetAutoFocus` 等后台搜索入口已从桌面 SDK 退役，旧服务通过自带 DLL 使用原有异步对焦。

当前内部版不包含本地 OLED/CUDA 链路：`cvCamera.dll` 不再导入 `cvOled.dll`，默认交付不含 `cvoled.dll`、`cudart64_12.dll`，C# 的 `CvOledDLL` 及其专用枚举也不再提供。原生导出 `CM_LedCalInit`、`CM_LedCalFind`、`CM_LedCalComBine`、`CM_LedCalFindHighDensity`、`CM_FindHighIndensityLed` 已删除；需要这些入口的旧插件不能直接使用此版本，按序号导入的外部二进制也需要重新核对。本地普通 LED 检测、远端 CVOLED 服务消息和流程节点不属于这条 DLL 依赖链。

旧 OLED/CUDA 部署的匹配 DLL、源码和恢复说明位于 `docs/_history/native-dependencies/oled-cuda/README.txt` 所在目录。恢复需要同步核对原生链接、托管声明和打包清单。

Release 构建的 `ValidateGaolitongNativeDependencies` 会在 Build 前检查 `glaDevSys64.dll`、`xGUSB64.dll`、`xGCOM64.dll`、`xserial64.dll` 和 `FTD2XX.dll` 是否存在；缺少其中任一文件就报错。这只是输入存在性门禁，不校验 DLL 能否加载、导出是否匹配或真实设备能否打开。README 也作为 NuGet 包说明打包，但其仓库相对链接不保证包内含有对应知识文件。

`cvCamera.dll` 的 log4z 日志在 `InitResource` 启动前读取进程环境变量 `COLORVISION_NATIVE_LOG_DIRECTORY`。C# 的 `cvCameraCSLib.InitResource` 在未显式设置该变量时，取当前 log4net 文件输出的实际目录，因此原生日志与主程序日志位于同一目录（安装版通常为 `%APPDATA%\ColorVision\Log`）；原生日志仍保留独立的 `.log` 文件、文件名和级别。外部程序可在首次初始化前设置该变量，例如 C# 调用 `Environment.SetEnvironmentVariable(cvCameraCSLib.NativeLogDirectoryEnvironmentVariable, @"D:\ColorVisionLogs")`，或 C++ 调用 `SetEnvironmentVariableW(L"COLORVISION_NATIVE_LOG_DIRECTORY", L"D:\\ColorVisionLogs")`。支持中文目录；路径按进程设置，不按相机句柄设置。直接调用 native 且未设置变量的程序保留原来的当前工作目录 `./log/` 默认值。日志目录在初始化时读取，运行中的日志配置更改不会自动同步；不要为切换日志目录额外调用设备资源初始化或释放。原生导出名称、序号及 `InitResource` 参数保持兼容。

默认交付不含 `cfg/sys.cfg`。配套内部版 `cvCamera.dll` 的相机创建接口在配置路径为 `null` 或空字符串时初始化内置曝光、相机、XYZ 通道和空校准列表；显式文件路径仍保留兼容支持。WPF 的本地相机和视频会话使用空路径创建，物理相机及校准参数继续通过既有 JSON 接口注入。不能混用尚未支持空路径初始化的旧 DLL；仅删除配置文件不能替代 native 更新。

配套内部版 `cvCamera.dll` 不再使用 `CameraAttribute.db` 或旧 `cvTableList` 数据表实现，也不再导入 `sqlite3.dll`。相机读出模式保留 SDK 默认值；制冷能力通过 SDK 查询，温控开关和目标温度使用现有相机配置，停止温控不再依赖属性库。默认交付不含 `cvTableList.dll` / `sqlite3.dll`，托管 SQLite 的 `SQLitePCLRaw` 与 `e_sqlite3.dll` 依赖继续保留。旧 DataTable / SQLiteBaseControl 的 C++ 导出已移除，依赖这些导出或导出序号的外部程序需重新核对。

默认交付也不捆绑 `cfg_files` 中的 IKap `510.vlcf` 和 MIL 的位深映射/DCF 采集配置。HK 的 MVS、GenTL、MVFG 驱动分支不使用这组默认配置；相机驱动仍须按实际设备安装。IKap/MIL 设备需要另行提供与设备匹配的采集配置，这不代表移除了这些相机 SDK 或改变了相机类型枚举。

内部版 `cvCamera.dll` 对 `HK_USB` 和 `HK_CARD` 的 BV/LV/LVTOBV 普通测量及视频采集默认直接调用已安装的 MVS x64 SDK；WPF 继续使用原有 `CM_*` 接口，不另设 HK 会话或兼容分支。旧后端预览的回调注销同时停止该回调启动的采集，重复注销及随后关闭不重复停止；重新注册先清理旧预览，再注册并启动。`CM_SetCallBack` 启动失败返回 `CV_ERR_CAM_BEGIN_LIVE`，注销时停止失败返回 `CV_ERR_CAM_STOP_LIVE`，回调设置失败返回 `CV_ERR_CAM_SET_PARAM`，原生 SDK 返回值和具体步骤写入 `CameraPreview` 日志；MVS 错误保留原始错误码。打开前通过 `CM_UpdateCfgJson(Cfg_Camera)` 顶层布尔字段 `useHikMvs` 选择后端：`true` 使用 MVS，`false` 使用旧 SCGDCamLayer。同一 JSON 的顶层整数 `hikBayerQuality` 可选 0 快速、1 均衡、2 最优、3 最优+、4 自研最优、5 自研最优+，仅用于 MVS 彩色拍照；视频固定使用 2（最优）。顶层布尔字段 `hikOutputBgr` 选择彩色输出顺序：`true` 输出 BGR，与旧后端及现有校正契约一致；`false` 保留 RGB，仅供对照。新管理器默认后端 `true`、质量 4、BGR 输出 `true`；后续配置缺少字段时保留已设置值。只传后端、质量或通道顺序字段不重置物理相机参数；非布尔后端/通道顺序、非整数或超出 0–5 的质量、已打开时改变任一偏好均失败，已有连接及输出设置保持不变。WPF 的本机偏好允许随时编辑，仅下次实际打开时下发。WPF 从新字段 `HikCaptureBayerMode` 获取彩色拍照偏好，默认 4。打开及切换模式时，按目标模式和像素格式设置实际 SDK 档位。切换失败时恢复原模式对应的档位。默认交付 BGR24/BGR48。

`hikBayerQuality=4`（最优）以海康 SDK 2 档作为原生 BayerRG16 转 BGR16 拍照的基准，其他彩色格式使用 SDK 3 档。`hikBayerQuality=5`（最优+）以 SDK 3 档为基准。自研 3 档优化限 GigE `MV-CH610-10TC-TF`、`9568 × 6380` 零偏移紧凑 BayerRG16 全幅软触发拍照并输出 BGR16，须通过合成图及同帧逐值校验。条件不满足或转换失败时用同一档 SDK，质量 5 在海康取图测试中使用 SDK 3 档参考。

9568 × 6380 全幅 BayerRG16 普通拍照输出 BGR 时，实际 SDK 档位 2 或 3 可校验 `BGR16_Packed` 直出。校验帧由 SDK 按实际档位转成 RGB16，再交换红蓝通道。这份 BGR16 用作本帧交付结果和同帧逐值比对的基准。直出转换失败或长度异常时，用同一 RAW 回退至实际档位的 RGB16 加换色。其它格式按 SDK RGB 输出及 `hikOutputBgr` 通道顺序处理。旧 SCGDCamLayer 的 HK 16 位转换也在需要时执行红蓝交换。

支持 AVX2 的电脑可对软件触发的紧凑 BayerRG16 图像进行 2 档方向插值。宽度至少 32 且为 16 的倍数，高度至少 4 且为偶数。首次用独立 SDK 句柄转换带低位变化与饱和边缘的合成图，并对同帧实拍的 SDK RGB16 加换色结果逐值比对。两项均一致后启用 `CustomQ2BGR16`。

独立诊断使用 `CM_ConvertHikBayerRg16Q2` 对同一原始帧执行自研 Q2，无需连接相机。输入与输出均为独立紧凑缓冲，长度以 16 位样本计，输出为交错 RGB16。诊断报告可用输出摘要核对同帧 SDK 2 档。

`HKCU\Software\ColorVision\HikMvs\BayerQualification\Q2` 下的 `DirectBgr16` 和 `CustomQ2` 分别保存两条路径的通过结果。同一 Windows 用户重启后，在相同图像尺寸、实际 2 档的紧凑 BayerRG16 转 BGR16 拍照时复用，且相机序列号、型号、固件与运行库身份须匹配。运行库身份包含 SDK 版本及 `MvCameraControl.dll`、已加载的 `MediaProcess.dll`、`FormatConversion.dll` 和 `CommonParameters.ini`（有则计入）以及 `cvCamera.dll` 的内容标识。持久身份或注册表不可用时按当前条件校验，可继续使用匹配的进程内记录。

命中自研记录后直接转换首张适用的 RAW。换曝光、增益或画面可继续复用。仅有 SDK 直出记录时，自研仍需完成首次验证。

自研转换失败时撤销对应记录，由 SDK 转换同一 RAW。自研插值使用当前帧的像素；局部 SDK 版本在连续转图时可能保留上一帧首列偶数行的红蓝位。

`HikMvsCapture` 的 `RequestedBayerQuality` 和 `BayerQuality` 分别记录配置档位与实际 SDK 档位。`Route` 表示实际交付路径，`QualificationMs` 记录逐值校验耗时，`SdkConvertMs`、`SwapMs` 和 `CustomConvertMs` 记录各转换耗时。`HikMvsBayerQ2` 和 `HikMvsBgr16` 以 `Qualification=Reused` 记录复用。

LV 为 Mono8/Mono16，忽略通道顺序偏好。平均取图与自动曝光仍使用原生相机层的既有逻辑，本地校正、翻转、缓存和保存仍由现有上层链路处理。CV 滤轮模式、其它采集卡型号及其它相机继续走原接口；MVS 后端不支持 HK 的 QHY 专用 Fast/FastEx 模式。

MVS 开始采集前自动配置触发参数，无需用户先在海康客户端设置：保留设备当前支持的 FrameStart 或 FrameBurstStart 选择，当前选择不适用时优先选择支持的 FrameStart，否则选择 FrameBurstStart；先关闭所有触发选择器，设置 AcquisitionMode=Continuous、TriggerSource=Software；设备提供 AcquisitionBurstFrameCount 时设为 1，使用 FrameBurstStart 时该节点必须可用。测量启用所选触发器，每次清理旧帧后发送一次软件触发；视频保持 TriggerMode=Off，由相机连续曝光，不逐帧清缓存或触发，允许采集与转换重叠。参数在打开及模式切换时读回确认，不增加每帧设参。关闭或打开中途失败时，停止采集后按相反顺序恢复原参数，不调用 UserSetSave。参数设置或读回失败仍明确报错，原生日志记录参数名与 SDK 错误码；不能把通用 -10009 打开失败一概认定为相机离线。调用 `MV_CC_OpenDevice` 打开设备，GigE 使用独占权限，CameraLink 按 SDK 规则使用控制权限；SDK 不支持所选质量、像素格式或必要接口时明确失败，不静默降低质量或切回旧采集。`HikMvsSDK`、`HikMvsOpen`、`HikMvsCapture` 原生日志记录 SDK 版本、相机序列号、像素格式、质量、曝光/增益、帧号、连续/软件触发模式及等待/转换耗时。模拟接口验证覆盖缓冲释放和关闭重开，不代表实机验收；质量 3 与质量 2 的像素结果可能不同，启用前须对现场亮度、色度、均匀性和 MTF 等业务指标及连续采集耗时做对照。

原始配置在仓库 `docs/_history/device-configs/ikap-mil/` 归档，不参与运行输出和默认安装包。该目录的 `manifest.json` 记录原始路径、字节数和 SHA-256，`README.txt` 说明按设备恢复工程复制项、安装器和共享清单的方法。恢复前应核对设备型号与位深，并在真实采集卡上验收，不能直接将历史配置当作所有 IKap/MIL 设备的通用默认值。

## 命名空间与程序集

`CVCommCore/` 和 `MQTTMessageLib/` 是本项目中的 C# 源码目录，保留 `CVCommCore.*`、`MQTTMessageLib.*` 命名空间，随默认 Compile 项编入 `cvColorVision.dll`。当前 `cvColorVision.csproj` 不生成两个同名独立程序集，也没有从仓库根 `DLL/` 引用 `CVCommCore.dll` / `MQTTMessageLib.dll`；不能把 `using` 的命名空间直接当成缺失 DLL 的清单。

当前 Engine 通过项目引用消费 `cvColorVision`，依赖该 Engine 的插件沿实际程序集引用和复制规则取得所需库。部署故障应同时核对插件的依赖清单、实际 DLL 版本以及 native 输入；托管类型来源和供应商 DLL 是两种依赖。

这些共享类型也参与本地计算：`CVCommCore` 的结果编号、点形状和布点参数用于 Flow 与历史结果；`MQTTMessageLib` 的 POI 数值模型同时用于本地测量写入和结果读取。注册、心跳、服务状态、传感器命令和校正消息仍服务于现有设备链路。算法手动面板与这些数据契约分别维护，移除面板不应改变消息字段、结果编号、CSV 列或模板内容。

旧版或外部插件仍可能引用独立的 `CVCommCore` / `MQTTMessageLib` 程序集身份。此时保留并交付其要求的匹配 DLL，不能仅因当前源码编译通过就删除它们，也不能把 `cvColorVision.dll` 改名来充当旧程序集。应以该插件的实际引用为依据决定兼容部署或重建；同名类型不证明二进制兼容。

## 签名与返回值不能统一推断

当前相机绑定使用 `CM_Open(IntPtr)`、`CM_SetExpTime(IntPtr, float)`、`CM_GetFrame(...)` 等声明。签名和使用方式见 `Camera/cvCameraCSLib.*.cs` 及实际设备调用方。

`cvCameraCSLib` 的原生操作返回值统一保留 `int`，包括曝光/增益、配置更新、回调、取源图、滤轮、自动对焦及图像处理操作；原先只有 `0/1` 的操作也预留整数错误码，不再按非零 `bool` 判断成功。当前这些操作成功值为 `CV_ERR_SUCCESS=1`，失败保留原始 `0`、平台错误码或 SDK 错误码。`CM_GetErrorMessage` 和 `GetAllCameraIDV1` 的字符串便捷入口同样返回原始整数结果；取源图便捷入口先检查尺寸查询的失败码，失败时不分配图像缓冲。由旧 `bool` 或 `void` 声明编译的调用方需要重新编译，原生导出名称与 32 位返回 ABI 保持不变。

取图使用 `GetFrameParam` 和 `ChannelParam` 序列化请求，空 `calibrationlist` 选择打包 RAW。旧 `ProjectSysCfg`、图像显示与拆合、测距和电机别名接口已移除。`CM_Reset` 必须传入原生的 `delayTimeMs`。C++ `bool` 参数使用一字节封送，Windows `BOOL` 返回值使用四字节封送。

连续帧和对焦回调返回 32 位 `int`，调用约定为 `StdCall`。SN 和设备模式字符串便捷入口先检查原生返回码，原生文本复制在容量不足时返回平台错误。

纯状态查询 `CM_IsOpen`、`CM_GetDeviceOnline`、`CM_IsFeatureAvailable`、`CM_IsBurstmodeAvailable` 仍返回 `bool`；无效句柄返回 `false`，不能被负数平台错误码误判为可用。`CM_GetSrcFrameInfo` 成功返回 `1`，尺寸、位深和通道数经引用参数输出。调用方按输出布局计算缓冲区容量。

本地取图、自动曝光和独立相机测试在设置曝光/增益失败时立即通过 `CM_GetErrorMessage` 构造错误，不继续采集；本地视频初始化检查采集模式、位深、曝光、增益和回调，界面手动设置和滑块调整失败也记录同一错误说明。

`CM_SwitchCaptureMode(handle, mode, bpp)` 为本地 MVS 的普通拍照/视频切换入口，成功返回 `1`。模式或位深改变时停止取流，按需调整原生像素格式，将视频切为连续采集、拍照切为单帧软件触发，读回确认后恢复取流并清理旧帧；相同模式及位深不重启取流。切换保留相机连接、ROI、曝光、增益及转换偏好，重复切换不追加原参数恢复记录。入口先停止并等待预览回调退出，再取得帧锁，避免回调与切换互相等待。旧后端返回 `CV_ERR_CAM_TYPE_NOT=-10030`，Engine 才使用原有关闭/重开方案；SDK 错误直接返回，不以重连掩盖失败。失败恢复先前格式及触发模式，无法恢复时关闭连接。`CM_SetTakeImageMode` / `CM_SetImageBpp` 仅可在相机关闭时设置。MVS 的 Fast/FastEx 模式仍不支持。

首次打开及切换共用位深初始化。LV 单色优先使用已列出或正在使用的原生 Mono8/Mono16。请求 16 位输出但没有原生 Mono16 时，保留当前 Mono10/12/14 或 Mono10/12_Packed 源格式，或从 8 位预览切回枚举支持的高位深单色格式。只有高位深源可用于 16 位测量。按真实源格式解包并将有效位左对齐为 16 位单通道输出，例如 12 位左移 4 位，保留全部有效位。Mono10/12_Packed 使用旧 GigE 分组打包规则，要求偶数行宽，按打包后的源字节数验证完整性。截断帧在写输出前失败，SDK 帧在所有路径归还。

LV Bayer 原始平面和 8 位彩色预览按原始 Bayer 相位选择对应格式，Packed 源也用于识别相位。仅在打开或切换到 MVS 16 位彩色采集时尝试切换 ADC。当 `ADCBitDepth` 枚举提供 `ADCBitDepth_16` 时，设置该值并读回确认。随后重新读取 `PixelFormat` 当前值和可用项，优先选择同相位的原生 Bayer16。仍缺少 Bayer16 时，选择相机列出或当前启用的同相位非打包 Bayer12，将每个样本左移 4 位放入 16 位容器，再按该相位执行既有的 SDK Bayer 插值。`CM_*` 返回 16 位 RGB/BGR 输出。SDK 切换后读回像素格式，未知彩色相位要求唯一的已列出候选。`HikMvsPixelFormat` 记录当前格式、请求位深、目标格式及枚举是否包含它。独立 MVS 诊断工具在 16 位彩色取样中采用相同的 ADC 探测与 Bayer 格式选择，对 Mono16 做原生单色采样。离线格式与缓冲测试仍需配合同一实机的新旧后端测量对照。

关闭连接时恢复打开前的 ADC 和像素格式。取图模式切换失败时优先恢复切换前的状态。该设置只作用于当前连接，不执行 `UserSetSave`。

`CM_GetAutoExpFrame` 为测量模式下的独立自动曝光返回达标帧，参数包含调用方持有的图像指针及 `uint64_t` 字节容量、图像尺寸/位深/通道数，以及各有三个 `float` 的曝光（ms）和饱和度数组。它保留既有曝光搜索算法；成功为 `1`，按既有目标饱和度及偏差检查最终图像，未达标返回 `CV_ERR_CAM_AUTO_EXP_NOT_CONVERGED=-10075`，SDK 失败保留原始整数码。Live 模式拒绝此帧返回入口，避免把改变曝光前排队的回调图像作为最终帧；视频窗口继续使用既有自动曝光及实时显示。曝光与图像来自同一次最终采集；MVS 曝光采用设置时的 SDK 读回值，旧 burst 取图保留该合成帧的有效曝光。单次彩色/灰度采集将曝光和饱和度复制到三个槽位；CV 三通道的数组按 X/Y/Z（R/G/B）排列，图像保持现有 BGR 布局。容量不足或失败时不修改调用方图像及结果输出。Engine 在持有帧期间复制独立预览，随后释放帧；独立自动曝光不写 CVRAW、缓存文件或数据库记录。实时视频与拍照前的数值自动曝光使用 `CM_GetAutoExpTimeEx`，原生 ND 测光继续使用 `CM_GetSrcAutoExpTime`。

直接 MVS 后端的 SDK 调用失败保留 SDK 原始 32 位错误码，通过 `int` 返回，例如 `MV_E_NETER=0x80000206` 的有符号值为 `-2147483130`；MVS 的成功值 `0` 在相机公共入口仍转换为平台成功值 `1`。参数校验、输出校验和非 MVS 后端保留原有平台错误码。`CM_GetErrorMessage` 识别 MVS 错误范围，按构建时从 SDK `MvErrorDefine.h` 自动生成的名称/英文说明返回解释；未知码仍输出原始十六进制值，不手工维护第二套数值定义。同线程立即查询时还可附带 SDK 操作名和相机 SN，按线程隔离且每次 MVS 操作重新清理上下文；跨线程查询仍能解释返回码本身，不承诺取到原调用的操作上下文。原生与托管日志仍沿用现有机制。

物理发现由 `CM_GetCameraIDV1` 返回与设备 ID 对齐的 `Transport` 和 `UsbVersion`。本地打开后，QHY 和海康 MVS 直连相机通过已有句柄调用 `CM_GetComputerUsbType`。QHY 取 SDK 的 SuperSpeed 标记，海康仅对 `MV_USB_DEVICE` 读取枚举描述符 `nbcdUSB`。版本 2 和 3 分别显示为 USB 2.0 和 USB 3.0。GigE、GenTL 和不明版本不产生 USB 降速提醒。版本查询不参与打开成功判定。

`HK_USB` 和 `HK_CARD` 搜索使用直接 MVS 枚举，不受搜索入口占位 `CV_MODE` 影响。`HK_USB` 枚举 GigE/USB；`HK_CARD` 包含多种海康采集卡，不能统一当作 CameraLink。逐一查找已安装的 `MvFGProducerCML.cti`、`MvFGProducerCXP.cti`、`MvFGProducerGEV.cti` 和 `MvFGProducerXoF.cti`，每类优先使用实际加载 SDK 的目录，再查已安装 MVS x64 runtime；分别调用 `MV_CC_EnumInterfacesByGenTL` 和 `MV_CC_EnumDevicesByGenTL`，从 `MV_GENTL_DEV_INFO` 复制序列号、型号及 CTI 索引，跨传输类型匹配配置的序列号，再调用 `MV_CC_CreateHandleByGenTL` 创建对应句柄。未安装的 CTI 或接口为空不终止其它类型搜索；单类枚举 SDK 错误写入日志并继续搜索其它类型，最终无设备且存在 SDK 错误时返回首个原始错误。两类枚举共用进程锁，复制 SDK 所有的接口及设备信息后再离开锁；CTI 保持加载，避免影响其它句柄使用的索引。GenTL 接口仅为 `HK_CARD` 必需，不影响 USB/GigE 的运行依赖。`HikMvsGenTL` 日志记录各 CTI 路径、接口数、各接口设备数与设备身份及 CTI 索引。创建句柄后，打开、普通测量、视频及模式切换共用 `HikMvsCamera`。现场需要已安装与采集卡匹配的 MVS/GenTL 驱动；新后端失败时保留 SDK 错误，不自动切回旧后端；CV 滤轮的实际采集后端保持原规则。`CM_GetCameraIDV1` 仅将 `1` 视为成功，SDK 负数错误原样返回；无设备返回 `CV_ERR_CAM_SCAN=-10005`，不再将失败包装为空列表成功。

`HikMvsSDK` 同时记录实际加载的 SDK 文件路径与宿主程序路径；默认 DLL 搜索失败后，依次尝试 `CommonProgramFiles(x86)` 和 `CommonProgramFiles` 下的 MVS x64 runtime。`GetImageBuffer` 超时保留 `MV_E_NODATA` 和操作名；`HikMvsTimeout` 记录触发参数读回，GigE 另记录本次取流的累计接收字节/帧数、丢帧、重发统计及流目标地址/端口节点。诊断接口或节点不可用时记录各自返回码，不覆盖原始采集错误。独立取图测试运行于 `ColorVision.Engine.exe`，主程序运行于 `ColorVision.exe`；测试成功只证明该次测试链路有效，不能据此认定主程序加载的 SDK、会话或程序防火墙规则一致。

MVS 视频回调丢弃坏帧、归还 SDK 缓冲并继续取帧，超时仍无有效帧才退出。`HikMvsPreview` 记录被丢弃的帧号和丢包数。维护版源码中的同步取帧在直接 GigE 报告 `nLostPacket > 0` 时可探测包大小，见 `HikMvsCamera::Impl::RecoverPacketSize`。探测与回滚仅作用于当前相机会话，视频回调沿用现有包大小。原生离线测试覆盖坏帧后取到好帧、缓冲归还、持续坏帧超时及同步取帧恢复，现场丢包表现仍需实机验收。

平台错误 `CV_ERR_CAM_ID_MATCH=-10007` 明确表示 ID 与枚举设备不匹配；`CV_ERR_CAM_OPEN=-10009` 仅表示设备打开失败。旧 SCGDCamLayer 普通打开日志记录请求 ID、枚举 ID、型号、模式和失败步骤，其指针接口未提供底层 SDK 错误码时明确标记不可用，不推断为 ID 错误。MVS 打开日志记录序列号、传输类型、失败操作及 SDK 错误。

交付时应核对 DLL 实际导出与结构布局，并在真实 MVS 环境验收采集。

接口混用 `int`、`bool`、`void`，成功值由具体入口决定。例如 `Spectrometer.GetErrorMessage` 把 `1` 作为成功而返回空字符串，不能套用“所有 native 调用返回 0 才成功”。绑定存在、构建成功或取得返回值，都不能单独证明采集、校准或输出已安全完成；验证设备动作仍需明确授权和真实状态证据。

## 先查什么

| 现象 | 第一检查点 |
| --- | --- |
| `DllNotFoundException` | native DLL 是否在 x64 输出目录，依赖 DLL 是否也在 |
| `EntryPointNotFoundException` | `EntryPoint` 名称、DLL 版本、供应商导出符号 |
| `BadImageFormatException` | x86/x64 位数混用、AnyCPU 配置 |
| `AccessViolationException` | `DllImport` 参数、数组长度、指针生命周期、释放顺序 |
| XYZ/CCT/xy/uv 数值异常 | `PoiMeasurementService` 的平面 CIE 布局、RAW 校正快照与采样区域 |
| 源表无响应 | 连接方式、端口/IP、输出状态、原生返回码日志 |

## 当前能力

| 能力 | 当前入口 | 说明 |
| --- | --- | --- |
| 相机 | `Camera/cvCameraCSLib.*.cs` | 打开关闭、预览、取帧、配置 JSON、自动曝光、ROI、滤轮和对焦 |
| 光谱仪 | `Devices/Spectrometer/` | 光谱设备绑定 |
| 源表/电源 | `Devices/PassSx/PassSx.cs` | 打开关闭、源模式、2/4 线、前后端口、电压电流、步进/扫描 |
| MQTT/设备 DTO | `MQTTMessageLib/`、`CVCommCore/` | 原生/设备链路相关消息和数据结构 |

## 检查

| 验收项 | 通过标准 |
| --- | --- |
| native DLL 就位 | `cvCamera.dll` 及其实际依赖能在 Release/x64 输出目录加载；隔离加载不需要 OLED/CUDA，实际导出覆盖当前 C# 声明 |
| 位数一致 | 主程序、插件、native DLL 都是 x64 |
| 相机链路 | 初始化、枚举/打开、取帧、关闭和释放能按真实设备流程跑通 |
| 源表链路 | 打开、设置源模式、读电压电流、步进/扫描、关闭有明确调用顺序 |
| 错误码 | 原生返回码能进入日志或上层异常，不被吞掉 |

## cvCamera.dll 原生构建约定

外部 `scgd_internal_dll` 维护分支已移除停用的相机与光谱仪本地许可校验、专用导出及静态库。以 Release/x64 隔离构建，用上一版随包 DLL 校验具名导出和退役清单后更新打包输入。导出序号可能变化，原生调用方须按名称绑定。

海康相机的 `CM_GetDeviceMode` 返回 MVS SDK 提供的型号文本。

## 验证入口与缺口

`NativeCameraErrorTests` 校验随包 DLL 导出、回调签名、取图 JSON 和错误码。设备通信与实际采集仍需现场验证。
