---
knowledge_id: "operations.camera-configuration"
knowledge_type: "topic"
status: "current"
summary: "相机参数的编辑入口、同步覆盖与保存；CameraID统一以物理配置为准，搜索保存身份并同步逻辑镜像，路径移动失败或被拒绝不等于取消路径变更。"
aliases: ["曝光","增益","相机参数","相机配置被覆盖","ROI","三通道曝光","ConfigCamera","ConfigPhyCamera","DisplayCameraConfig","CameraRunParam","ApplyTo","IsExpThree","LocalVideoRoi","includeCameraId","本地相机ID","逻辑相机绑定","相机数据路径","光心","畸变光心","十字寻引"]
code_paths: ["Engine/ColorVision.Engine/Services/Devices/Camera/Configs/ConfigCamera.cs","Engine/ColorVision.Engine/Services/Devices/Camera/DeviceCamera.cs","Engine/ColorVision.Engine/Services/Devices/Camera/DisplayCamera.xaml.cs","Engine/ColorVision.Engine/Services/Devices/Camera/EditCamera.xaml","Engine/ColorVision.Engine/Services/Devices/Camera/EditCamera.xaml.cs","Engine/ColorVision.Engine/Services/Devices/Camera/Templates/CameraRunParam/CameraRunParam.cs","Engine/ColorVision.Engine/Services/PhyCameras/Configs/ConfigPhyCamera.cs","Engine/ColorVision.Engine/Services/PhyCameras/Configs/CameraParameterLimit.cs","Engine/ColorVision.Engine/Services/PhyCameras/Configs/PhyCameraCfg.cs","Engine/ColorVision.Engine/Services/PhyCameras/EditConfigPhyCamera.xaml.cs","Engine/ColorVision.Engine/Services/PhyCameras/PhyCameraConfigEditor.xaml.cs","Engine/ColorVision.Engine/Services/PhyCameras/PhysicalCameraModelSelection.cs","Engine/ColorVision.Engine/Services/PhyCameras/InfoPhyCamera.xaml","Engine/ColorVision.Engine/Services/PhyCameras/PhyCamera.cs","Engine/ColorVision.Engine/FlowProcessing/Nodes/LocalCameraNode.cs","Engine/ColorVision.Engine/FlowProcessing/Editor/FlowNodeContextMenuService.cs","Engine/ColorVision.Engine/FlowProcessing/Editor/CameraNodeCreationDefaults.cs"]
related: ["operations.camera","operations.physical-camera","operations.device-configuration"]
---

# 相机参数来源、同步与保存

相机参数分别保存在物理配置、逻辑服务配置、显示参数和流程节点/模板中。本页说明从哪里修改、何时同步，以及保存的影响范围。先确认执行的是远程手动采集、本地视频还是流程节点，再核对下表中的参数来源；执行与完成判据见[相机服务](./camera.md)。

## 参数放在哪一层

| 对象 / 源码入口 | 负责的状态 |
| --- | --- |
| `ConfigPhyCamera` | 物理型号、模式、通道/位深、CFW、电机、曝光/增益默认值与范围；`CameraCfg` 另含传感器 ROI、温控等物理参数 |
| `ConfigCamera` | 逻辑服务的 `CameraCode` / `CameraID`、采集模式、通道/位深、自动曝光开关与范围、ND/CFW 和电机/对焦 |
| `DisplayCameraConfig`（`DisplayCamera.xaml.cs`） | 按逻辑设备 `Config.Code` 获取；手动采集的曝光、增益、平均次数、翻转、模板选择和“本地取图保存文件”，以及本地视频 ROI/显示偏好；饱和度字段也在这里，不在 `ConfigCamera` |
| `CameraRunParam` | 参数模板里的曝光、增益、平均次数、焦点/光圈等；不是显示参数的别名 |
| `LocalCameraNode` | 用节点自身的 `ExpTime`、`Gain`、`AvgCount` 构造 `CameraRunParam`；右键新建时从相机显示参数取一次初值，此后仍使用节点自身保存的值 |
| `DisplayCameraConfig.RealtimeFocus` | 主预览与本地相机窗口按逻辑相机共用 `IsEnabled` 和 `Algorithm`。默认开启，算法为 `VarianceOfLaplacian`。原全局值不迁移 |

## 编辑入口与物理配置同步

编辑物理参数时，在“物理相机管理”选择目标相机，再点击详情区的“修改配置”。编辑逻辑服务时使用该逻辑相机的 `EditCommand`，此入口要求管理员权限。逻辑配置窗口选择物理相机后，自动将其参数带入编辑副本。点击“提交”时核对逻辑 `Code` 与物理 `CameraCode`，提交后才保存绑定。

启用 **使用本地相机** 后，**自动连接**（`DisplayCameraConfig.LocalAutoConnect`）默认关闭。开启后，程序启动时在设备目录首次就绪后尝试连接一次，跳过已打开、正在操作、视频或服务占用的相机。手动关闭后刷新目录不会重新打开。关闭本地模式后显示 **服务自动连接**（`ConfigCamera.IsAutoOpen`），保留原值。两个开关[分别保存](./configuration.md#自动连接)，本地流程节点仍可按需连接。

启用 **使用本地相机** 后，从相机面板的聚焦齿轮或流程节点打开 **自动聚焦参数**。以下设置用于本地“最大差异”对焦，包括拍照前对焦。微对焦和其他搜索方式不使用这两项。

- **拟合方式**（`FocusFitMode`）默认 **全区间二次拟合**，等权使用全部精扫点。
- **高级参数 → 拟合评分容差（%）** 允许 0–100 的小数，默认 1。复拍分可比精扫最高分低至多该百分比，设为 0 时须更高。未通过则保留精扫峰。最终分数须高于 **高级参数 → 评价值下限**。

选择 **跟随设备** 时使用相机设置。节点和本地模板单独保存的拟合方式、容差优先，旧参数缺少哪项就沿用相机对应的值。应用到节点不修改相机设置。日志 `[LocalAutoFocus] Begin` 的 `FitMode`、`FitScoreTolerancePercent` 记录实际选项。

**自适应小窗口二次拟合** 从精扫最高点附近的 5 个实测点开始，靠近一端时平移窗口。抛物线须开口向下，顶点在窗口内，且曲线中点高出两端连线的幅度大于拟合残差标准误。不满足时依次尝试 7、9 个已有精扫点，不追加扫描。

**高斯距离加权二次拟合** 使用全部精扫点，以实测峰为中心，按实际电机距离加权。距离 d 以精扫步长为单位，权重为 exp(−d²/(2σ²))。在自动聚焦参数中设置 σ，默认 1，须大于 0。减小 σ 可减弱远端不对称曲线的影响。只接受开口向下且顶点在实测区间内的抛物线。

后两种方式遇到端点峰直接选中并标红，提示向该侧扩展。连续同分的内部峰或整段同分取中间实测点。有效峰位最多复拍一次，拟合失败时保留实测峰。

悬停或点击 **?** 查看搜索、评价、拟合与复拍说明。**总超时（秒）** 可直接编辑。能预估采样点数时，从最近 7 份本机日志各末尾 4 MiB 中取同一相机、同一评价方式最近最多 5 次成功的“最大差异”对焦，排除微对焦与硬件 ROI 测试。每次总耗时除以采样数，取中位数乘预计点数（含 0–1 次复拍）。无匹配记录时不显示时间。上限可能超时只提示，不修改超时值。曝光或电机速度变化后需重新核对。

拍照模式下执行手动移动时，使用移动后预览帧的全幅原始数据计算清晰度。沿用本机对焦评价方法，未配置时用方差法。浮窗显示方法、评分和对应位置，启用 VID 后同时显示 VID。评分不改变移动结果，不另拍、不入库。视频点动和回零不触发此取图。

应用日志中 `[LocalAutoFocus] Sample` 按采样顺序记录目标位置和实测分，包括重复位置和拟合复测。完成记录的 `Position` 是目标，`ActualPosition` 是启用回读时的实际位置，`VidMm` 和 `VidSource` 表示 VID 及换算来源。开启自动保存时，两张对焦图还标出最终位置、评分和已启用的 VID。

### 对焦点去重（24 小时）

在本地相机 **修改配置 → 设备与连接** 中按相机开启，默认关闭。仅用于返回 VID 的完整自动聚焦。微对焦、直接读位置、标定及拍照前不返回 VID 的聚焦不参与。

1. 聚焦照常选点、移动和回读。**VID 使用电机到位读数** 开启时以回读位置为起点，关闭时以选中的目标位置为起点。
2. 开启后只检查同一物理相机最近 24 小时的输出坐标。起点已用过时，在搜索范围与原标定分段的交集内依次尝试 `+1、−1、+2、−2…`，选最近的空位。没有空位时，按偏移量上次使用时间从早到晚，取首个可用的带符号偏移加到本次起点，此时坐标可以重复。
3. 用本轮标定文件换算输出点。换算、偏移、修正和舍入结果均不参与选点，最终 VID 仍可能重复。面板、流程输出、对焦图片、曲线和 CSV 的选中点使用输出坐标。原始采样和评分保留在日志中。调整不驱动电机，也不复拍，手动读位置会显示实际坐标。输出坐标可能与拍摄位置不同，按 VID 判定的工位应核对限值附近的样品。

开关关闭时仍记录历史。历史保存在本机 `%LOCALAPPDATA%\ColorVision\Camera\AutoFocusVid.db` 的 `AutoFocusVid` 表，重启保留，下次记录时清理过期行。通过相机 ID 和时间查 `[AutoFocusVid]` 日志。`ReadbackOffset` 是回读与目标之差，`OffsetPulses` 是输出与换算起点之差，`ReusedOldest` 表示复用偏移。表中 `OriginalVidMm` 与末列 `VidMm` 保存调整前后的相机 VID，尚未应用项目的单位和 K/B 修正。历史库不可用时，关闭去重仅记警告，开启去重则本次聚焦返回失败。

新建或编辑物理相机时，仅 `QHY_USB` 显示 **温控** 开关（`CameraCfg.tempCtlChecked`）。新建配置或缺少该字段时默认关闭，开启后显示目标温度和温度查询时间间隔。切换到海康等其他型号时隐藏这三项，保留已填写的值。当前交付的相机后端仅为 QHY 接入目标温度调节，具体设备还需由 SDK 确认支持制冷。

物理配置窗口将 ROI 和光心各放在一行。“相机参数”底部的“参数限制”分别提供增益和曝光时间的最小值、最大值和默认值。底层的 `ObL`、传输速率、偏移和增益字段从表单隐藏，原有值仍随配置读取和保存。

最小曝光默认为 1 ms。旧配置或手动输入的最小曝光为 0 时，编辑器自动改为 1 ms，不弹窗。若默认曝光为正且小于 1 ms，则用该默认曝光作为下限。已有的正数下限和增益下限保持不变。确认保存后才写入配置。

物理配置的“相机类型”选择型号 `CameraModel`。本地相机和当前相机服务使用型号与模式 `CameraMode` 打开相机。旧配置中的 `CameraType` 会被忽略，重新保存时省略该字段。服务 2.2.0.123 之前的实现曾按它选择模式，旧工位升级前需核对服务版本和已保存的型号、模式。只有 `CameraType` 的旧配置不能自动推导这两项。

`ConfigPhyCamera.ApplyTo` 复制通道、CFW、电机、模式、型号、采集模式、位深以及手动取图的曝光、增益范围。默认同步 `CameraID`。传入 `includeCameraId: false` 时由调用方设置已核对的 ID。

电机配置的“启用电机”排在最前面，关闭时隐藏电机的详细参数及 VID；开启后恢复原有参数，不清空串口、行程或映射文件。VID 同样先显示“启用 VID”，关闭时隐藏映射文件和拟合参数。显示条件使用共享属性编辑器的元数据，物理配置窗口和通用属性编辑入口保持一致；独立电机设备使用的基础配置仍直接显示其参数。相机联动 `IsCameraLinkage` 默认 `false`，不在可编辑界面显示，保留已有配置值的读取与保存兼容；它控制电机连接失败是否使相机打开失败，不是自动对焦开关。

在逻辑配置窗口选择物理相机只更新草稿的 `CameraCode`。确认保存时，`DeviceCamera.Save()` 按绑定的物理配置同步 ID。物理配置保存触发 `PhyCameraConfigChanged` 时也会同步。

`CameraCode`/MD5 是不变的物理绑定，`CameraID` 由该物理相机持有。构造、重新关联、物理 ID 更新和设备保存均同步逻辑镜像；打开本地或服务相机时也重新读取物理 ID，避免使用旧调用参数或旧逻辑 ID。完整 `MD5(CameraID)` 必须与物理 Code 相符，不能以部分匹配或列表第一台替换绑定。已绑定设备在本地相机管理中不能独立修改 ID；未绑定的独立本地相机保留手动选择能力。

显式搜索在当前配置库保存已匹配物理相机的 ID，再同步相同存储中绑定它的相机与校准设备；只更新身份字段，不调用设备 `Save()`、物理参数 `ConfigChanged` 或服务重启，也不重置曝光、增益或校正配置。逻辑配置保留 `CameraID` 字段以兼容旧协议，不能作为独立身份来源。搜索不创建尚未配置的相机、不清空未发现相机的 ID，失败诊断中的重新检测也不写配置。

提交设备配置改动时先检查是否允许切换物理绑定，再将编辑副本写回，按 `CameraCode` 重新关联并执行[数据库保存与服务重启](./configuration.md)。只修改“使用本地相机”时，提交将偏好保存到本机显示配置。关闭窗口会放弃未提交的改动。相机仍由本地会话、视频或服务占用时，切换绑定会提示先关闭相机。窗口选择列表仅包含尚未关联逻辑相机，或关联相机 `Name` 与当前设备相同的物理对象。全局唯一绑定须单独核对。

新建手动取图显示配置时使用物理相机的曝光和增益默认值。物理配置保存后，`DeviceCamera.PhyCameraConfigChanged` 重新应用范围，并将显示端的增益、单路和 R/G/B 曝光重置为新默认值。旧配置继续使用 `GainMin/GainMax/GainDefault`、`ExpMin/ExpMax/ExpDefalut` 六个存储字段。

旧逻辑配置中的 `ZBDebayer` 随配置读取和保存。远程相机服务仍使用该字段选择部分 LV→BV 采集路径的去马赛克方式。物理配置窗口的模式下拉框仅在当前使用 `LVTOBV_MODE` 时显示这一选项。这是从单通道 Bayer 数据生成三通道图像的兼容模式。

## 曝光、通道与模板的区别

`ConfigCamera.IsExpThree` 的条件是 `TakeImageMode != Live && CameraMode == CV_MODE`；`IsChannelThree` 则只检查 `Channel == Three`。三通道图像不自动意味着发送三份曝光，Live 模式也不走这一三曝光分支。

远程手动采集根据 `IsExpThree` 发送显示端 `[ExpTimeR, ExpTimeG, ExpTimeB]` 或 `[ExpTime]`，并读取所选校准、自动曝光、HDR 模板。选择有效校准模板后，面板会立即把增益同步为该模板引用的校正组增益并禁止编辑，与远程服务端的覆盖顺序保持一致；选择 `Empty` 后恢复增益编辑。自动曝光返回还可更新显示曝光/饱和度和 `Config.NDPort`，因此这些值可能被成功响应改写。

流程属性面板中的直接增益相机节点（包括 CV、L/BV 和“本地相机取图”）使用同一规则：选择校准模板后同步并锁定校正组增益，清除模板后恢复编辑。节点下拉框不增加 `Empty` 项，使用已有的清除按钮移除选择。节点切换相机设备时会按新设备重新解析；本地节点执行时还会再次使用校正组增益，保证未打开属性面板的旧流程也不会把旧增益用于取图。

本地相机管理同样会同步并锁定校正组增益，同步后的 `DisplayConfig.Gain` 会用于本地 `CM_SetGain` 和取图元数据。如果窗口由“本地相机取图”节点打开，该增益也会同步回节点参数。

`CameraRunParam.SetAllExposure(value)` 同时写四个曝光字段；`LocalCameraNode.BuildCameraParameters()` 用它构造节点参数，并拒绝非有限/非正曝光、非有限/负增益以及小于 1 的平均次数。这是该节点的检查，不能扩展成所有配置入口都有同样数值校验。改参数模板、显示面板和节点字段是三件不同的事。

流程编辑器右键新建 L/BV、CV、本地“相机取图”和三个直接填写参数的 AOI 相机节点时，会从对应逻辑相机面板读取一次曝光、翻转、平均次数、增益和所选校正模板。内置流程在生成草稿时，对预选的“相机取图”和 L/BV 相机执行相同的初始化。CV 节点保留 R/G/B 三路曝光；其余节点使用单路 `ExpTime`。若校正模板绑定的校正组指定增益，以组增益作为初值。节点设备代码还是默认占位值且找不到同名相机时，使用首个可用的逻辑相机并写入其设备代码；没有可用相机或源参数无效时保留节点原有默认值。已保存流程的加载、复制、导入和拖拽不执行这次同步；创建后更改手动面板也不会回写已有节点。通用/模板型相机和循环取图节点继续按自身的模板或循环参数运行。

## 两种 ROI 与物理保存约束

物理 ROI 由 `ConfigPhyCamera.CameraCfg` 的 `PointX / PointY / Width / Height` 定义，经 `PhyCameraCfg.ROI` 编辑。`DisplayCameraConfig.LocalVideoRoi` 按逻辑相机保存画面坐标，预览会话独立持有该 ROI 和当前翻转。主面板和本地相机窗口按当前翻转显示画面，清晰度与十字引导共用画面到原始帧的 ROI 换算。未选区域时使用整帧。

本地取图生成的内存帧沿用相机成功打开时提交的物理 ROI。即时校正和流程中的后续本地校正都据此定位校正图，连接期间编辑配置不会改变已采集帧的区域。保存到 CVRAW 后，重新导入也可使用这份采集记录。

`EditConfigPhyCamera` 使用配置克隆和独立的 CFW 编辑副本。确认时，对 `HK_USB / HK_CARD / HK_FG_CARD` 检查物理 ROI 宽高是否按 `PhyCameraCfg.HkRoiAlignment`（32）对齐。未对齐时显示当前值和未对齐项，询问是否继续保存，默认选择“否”；选择“是”按原值继续保存，选择“否”或关闭提示则停留在配置窗口。此提示不强制调整 ROI，也不包含所有型号/坐标合法性检查，不应宣称每个保存入口都执行了它。

编辑已有物理相机时，只有同一 Code 的成功扫描结果指向唯一 SDK，才按该 SDK 限制型号。原型号在该范围内时保持选中，否则在编辑副本中预选检测型号，确认保存后生效。缺少扫描结果或检测到多个 SDK 时，可选全部型号。从扫描结果创建时，初始 Code 使用本次检测的 SDK，改选 Code 后按新的 Code 重新计算。`MIL_CL_CARD` 和 `MIL_CXP_CARD` 同属 MIL SDK。高级属性编辑和提交均检查当前允许的型号范围。

创建与编辑物理配置的 `PhyCameraConfigEditor` 按相同规则约束可选通道：BV 可选单通道或三通道，CV 固定三通道，LV 固定单通道并隐藏通道选择。切换到 CV 模式启用 `CFW.IsUseCFW` 并选中 CFW 分类，切换到其他模式关闭该开关并返回可用分类；初次载入保留原有 CFW 开关。`PhyCamera.SaveConfig()` 保存前还会规范化 CFW：不启用时清空 `ChannelCfgs` 并关闭 `IsCOM`；绑定独立 ND 设备时清空串口名，否则清空 ND 绑定代码。这些不是只影响显示的开关。

物理相机参数页的“光心 (px)”保存于 `ConfigPhyCamera.CameraCfg.OpticalCenterX/Y`，使用未翻转图像的像素坐标，两项有限且非负时一起生效，0 是有效值。可手动编辑；缺失或不完整时先尝试读取该相机已有的本机畸变校正，无有效文件则保持缺失。十字寻引界面的中心框直接只读绑定 `PhyCamera.OpticalCenter.X/Y`，缺失时显示“图像中心”，检测时使用当前帧宽高的一半。预览翻转时参考点同步变换。旧显示配置中的独立中心字段不再参与计算。

`PhyCamera.OpticalCenter` 和统一的 `RefreshOpticalCenter` 接口负责读取、缓存及持久化，不依赖 `View` 或已打开的图像页签。首次读取光心、加载或刷新物理相机时，已有有效物理配置直接采用，缺失时遍历已登记的畸变资源（包含校正组中的资源），从按行排列的 `cameraMatrix[2]`、`cameraMatrix[5]` 读取 X/Y，以最后一份有效文件赋值并保存。

整包校正上传成功后调用一次刷新接口，按本次导入顺序遍历畸变文件，最终保留最后一份有效光心；导入或生成单个畸变文件成功后也调用该接口。有效导入会覆盖已有光心，不可读或无效文件保留已有值。刷新通知使界面绑定更新；该接口单独持久化光心，不触发完整 `SaveConfig()` 的曝光/增益重置和服务同步。

十字寻引参数区及相机属性中的“编辑相机配置”入口打开关联物理相机的编辑窗口；未绑定相机或无管理员权限时不可用。此窗口保留原有完整配置保存流程，保存后也会刷新光心绑定。本地拍照直接读取物理相机的光心记录，与界面是否打开无关；历史图像不随当前配置补写。

## 改数据路径与保存的副作用

采集数据基础路径通过“设备配置 → 配置路径”设置。新建物理相机使用默认文件服务配置，编辑已存在的物理相机时沿用保存的 `FileServerCfg`。校正资源记录若保存了完整路径，读取时直接使用该路径。只保存文件名的旧记录按原 `FileBasePath/<相机Code>/cfg` 读取。

修改相机配置前核对目标设备、关联服务和操作权限。配置写入后，现场验收还需确认服务及硬件采用了新参数。

## 验证与排障入口

参数不一致时，按“当前入口 → 逻辑设备与物理绑定 → 本次读取的配置对象 → `ApplyTo`/回调覆盖 → 实际请求参数”核对；物理导入可能重置配置的独立风险见[物理相机管理](./camera-management.md)。

现场验收需核对 MySQL 配置、服务重启、校正文件读取及真实采集。相机身份改变后确认旧连接已释放且取图来自新绑定。
