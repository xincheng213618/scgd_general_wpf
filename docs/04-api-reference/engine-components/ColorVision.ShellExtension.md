---
knowledge_id: "engine.shell-extension"
knowledge_type: "topic"
status: "current"
summary: "Explorer 的 CVRAW 详细信息、CVRAW/CVCIE 缩略图，以及安装器、ServiceHost 和源码脚本的注册边界。"
aliases: ["文件关联注册","文件关联","FileAssociationHelper","RegisterFileAssociations","CVRAW 详细信息","CVRAW 资源管理器属性","CVRAW 位深","CvRawPropertyHandler","资源管理器没有cvraw缩略图","cvcie缩略图颜色不对","缩略图读取会锁文件吗","注册缩略图","卸载缩略图","ColorVision.ShellExtension","CVThumbnailProviderBase","CVRawShellThumbnailProvider","CVCieShellThumbnailProvider","IInitializeWithStream","GetThumbnail","Register.ps1","RegisterThumbnail.ps1"]
code_paths: ["Native/ColorVision.CvRawPropertyHandler","Engine/ColorVision.ShellExtension","Engine/ColorVision.FileIO/CVFileUtil.cs","ColorVision/Update/Export/FileAssociationHelper.cs","ColorVision/ServiceHost/ServiceHostManagerWindow.xaml.cs","UI/ColorVision.UI/ServiceHost/IColorVisionServiceHostClient.cs","src/ColorVisionServiceHost/ServiceHostCommandHandler.cs","src/ColorVisionServiceHost/Tasks/RegisterThumbnail.ps1","src/ColorVisionServiceHost/Tasks/UnregisterThumbnail.ps1","src/ColorVisionServiceHost/Tasks/RegisterFileAssociations.ps1"]
related: ["engine.index","engine.file-io","platform.service-host","delivery.update"]
---

# Explorer 详细信息、缩略图与 COM 注册

`ColorVision.ShellExtension` 将 `.cvraw` / `.cvcie` 的像素转换成 Explorer 缩略图，不参与主程序图像编辑、Flow、结果 overlay 或文件写回。文件头、像素布局与库 API 由 [ColorVision.FileIO](./ColorVision.FileIO.md) 负责；缩略图是便于辨识的显示结果，不能作为 CIE 色彩、检测或标定结果。

工程继承当前 `net10.0-windows` / x64 目标，启用 `EnableComHosting`、`EnableDynamicLoading` 和 unsafe 代码。部署需要同一输出中的 `.comhost.dll`、托管 DLL、FileIO 及 OpenCvSharp 托管/native 依赖。编译成功只证明制品生成，不证明已注册或 Explorer/COM surrogate 已加载正确版本。

## CVRAW 详细信息

Windows x64 全量安装器和新版 `ColorVisionServiceHost` 共用 `%ProgramFiles%\ColorVision System Components\CvRaw`，在此安装并注册 `ColorVision.CvRawPropertyHandler.dll` 和 `ColorVision.CvRaw.propdesc`。完成注册后，可以在 Explorer 中右键 `.cvraw`，进入「属性 → 详细信息」，或用 Explorer 的详细信息窗格查看常用字段。

从旧版进行小版本更新时，更新包按原有流程更新 ServiceHost。新版服务启动后，从自身配套资源补齐已安装电脑的 `.cvraw` 属性注册。系统副本位于主程序更新目录之外。全量安装器和 ServiceHost 共用机器级完成记录和组件锁。CVRAW 系统组件版本 `1` 只在全部注册成功后记录完成，同一版本的后续更新和开机均跳过。出现文件占用或注册失败时，ServiceHost 写日志并留待下次服务启动静默重试，前台不弹窗，也不重启 Explorer。

全量安装器遇到 CVRAW 注册错误时记录原始 HRESULT，主安装可继续。Windows 返回 `INPLACE_S_TRUNCATED` 时，ServiceHost 按属性名称和属性键检查本组件的全部属性。注册仍未齐全时保留本次首次部署的文件供后续检查，完成记录保持缺失。

未登记为每计算机安装的便携目录不会触发注册。发现第三方 `.cvraw` 属性处理器时，ServiceHost 保留现有绑定。新版全量安装器负责卸载组件并清除对应完成记录。仅通过增量升级的旧版 MSI 原本没有这个组件，使用该旧版 MSI 卸载时可能保留扩展。

| 属性 | 取值 |
| --- | --- |
| 尺寸、宽度、高度、位深 | Windows 标准图像属性。位深为每像素的总位数，例如三通道 16-bit 为 48 bit。 |
| 通道数、单通道位深、CVRAW 格式版本 | 从 CVRAW v1、v2、v3 文件头读取。 |
| 曝光时间、各通道曝光 (ms) | 标准曝光时间在所有通道都有有效且相同的曝光时提供。各通道曝光按文件头的顺序显示，缺失的通道留空。 |
| 增益、ND 滤镜位置 | 增益为文件头中记录的有限值。ND 表示滤轮位置，优先采用 v3 头中的非负值，其次读取采集记录，位置 0 为有效值。 |
| 拍摄时间、设备名称、相机厂商、型号、模式和序列号 | 从采集记录读取，拍摄时间使用 Windows 标准日期属性。设备身份及时间以文件内的记录为准。 |
| 采集通道顺序、平均帧数、传感器裁剪区、光学中心 | 采集通道顺序为采集记录中的通道名称。裁剪区和光学中心基于翻转前的像素坐标，显式记录的全零裁剪区显示为「全幅」。 |
| 校正模板 | 从校正来源记录读取；模板名称可用于追溯。 |

属性处理器使用 Windows `IPropertyStore` 和 `IInitializeWithStream`。读取文件头、核对像素负载范围后，直接定位附加记录。在尾部有效、主体不超过 256 KiB 且 SHA-256 完整时读取 v1 采集和校正来源记录。缺失或不可读的附加字段返回空值，已有头部字段仍可显示。无效头或截断像素负载不产生图像属性。处理器对文件只读，像素负载和源文件名均跳过。注册后其他 Windows 属性系统客户端也能查询这些值。正式验收需在独立 Windows 环境确认安装、详情页、Explorer 的详细信息窗格和卸载后的实际行为。

## 输入、读取与资源生命周期

`CVThumbnailProviderBase` 实现 `IInitializeWithStream`、`IInitializeWithFile` 和 `IShellThumbnailProvider`，不是主程序中的图像加载器。

- 流初始化在同一 `IStream` 读取头部及所需像素，按块补齐短读。三通道 CIE 先核验所声明的完整 XYZ 负载长度，再仅读取 X 平面。初始化结束即释放输入 COM 流，后续生成位图只使用已读取的像素。
- 路径初始化仅保存非空路径，返回成功时尚未检查文件存在、格式或像素。`grfMode` 不用于选择实际打开权限。
- `GetThumbnail` 优先使用初始化时读取的像素，路径模式在同一个 FileIO 流读取头部和像素，并在转换前归还流。像素解释由 COM 绑定的 provider 类型决定。磁盘流使用 `FileAccess.Read + FileShare.Read`，Shell 流的共享由其提供方决定。
- 每次 `GetThumbnail` 结束后释放临时 Mat 和 `CVCIEFile`，后续请求需重新初始化。`cx` 只限制输出大小，CIE X 平面和 CVRAW 像素仍按原分辨率读取。

## 像素到 HBITMAP 的显示语义

| provider | 注册身份 | 当前像素解释 |
| --- | --- | --- |
| `CVRawShellThumbnailProvider` | `{7B5E2A3C-8F1D-4E6A-B9C2-1D3E5F7A8B9C}` | 按 `Rows/Cols/Depth/Channels` 直接创建 Mat，未进行 CIE 平面转交错或色彩空间转换 |
| `CVCieShellThumbnailProvider` | `{8C6F3B4D-9E2A-5F7B-C3D4-2E4F6A8B9C0D}` | 三通道时读取内嵌 X 平面并按单通道显示。其它通道数直接创建相应 Mat |

两个 provider 对非 8-bit 数据先做 MinMax 归一化到 0–255 并转为 8-bit；因此缩略图亮度是显示拉伸，不保留原始测量量纲。基类按 `cx` 等比缩小、不放大，使用 Area 插值，宽高至少 1 像素；最终单通道转 BGR、四通道转 BGR 并丢弃 alpha，输出顶向下、行跨度四字节对齐的 24bpp DIB，`pdwAlpha = WTSAT_RGB`。成功的 `HBITMAP` 交给调用方持有，provider 只释放中间对象。

注册入口以 FileIO 自定义头和 provider 的固定类型为准。读取像素前要求正数尺寸、1/3/4 通道、8/16/32/64 位，以及覆盖图像布局的完整负载。声明负载内超出布局的字节会跳过。输出 DIB 的跨度和总长度在原生复制前校验。

## 注册入口与副作用

注册、卸载和缓存清理是有状态维护操作，不是普通文档或构建验证；执行前必须明确授权目标安装目录、提权、受影响进程和缓存删除。不要因 Explorer 显示异常就自动执行卸载或重启。

| 入口 | 目标与绑定 | 副作用及兼容边界 |
| --- | --- | --- |
| `Engine/ColorVision.ShellExtension/Register.ps1` | 要求管理员；优先选源码目录下 Debug x64 `net10.0-windows` 的 comhost，缺失才选 Release；`.cvraw` 和 `.cvcie` **都绑定 RAW CLSID** | `regsvr32` 注册、写 HKCR 和已有 HKLM Approved 项，然后强制停止/重启 Explorer，删除当前用户缩略图及图标缓存 |
| 同目录 `Unregister.ps1` | 要求管理员；移除两种扩展名绑定和 RAW Approved 值；仅查找 Debug comhost，无 Release 回退 | 有 DLL 才调用 `regsvr32 /u`，但不检查退出码；重启 Explorer、清缩略图缓存，不清图标缓存。脚本完成文字不能证明已卸载曾注册的 Release DLL |
| ServiceHost 的 `register-thumbnail` / `unregister-thumbnail` | 使用请求的 `appDirectory`，分别绑定/移除 RAW 与 CIE CLSID；当前 UI 传主程序所在目录及用户 Explorer 缓存目录 | 通过 `RegisterThumbnail.ps1` / `UnregisterThumbnail.ps1` 执行静默 `regsvr32`，只强制结束加载 `ColorVision.ShellExtension.dll` 的 `dllhost.exe`，不重启 Explorer；尝试删除传入目录中的两类缓存 |

[工位备份包](./workstation-backup.md)的 `.xbak` 关联由 `RegisterFileAssociations.ps1` 写入，使用 `ColorVision.Launcher.xbak` 和带引号的 `-i` 文件参数。它打开恢复界面，不进入安装流程。旧 `.sql` 沿用用户的文件关联。

`ServiceHostManagerWindow` 提供上述维护动作，`FileAssociationHelper` 封装文件关联服务调用。ServiceHost 将命令映射到自身 `Tasks` 中的固定脚本，并要求 broker ticket；客户端 UI 不需要自行启动源码目录的管理员脚本。调用身份、票据与超时的统一边界见[本机权限代理](../../03-architecture/components/service-host.md)。`RegisterFileAssociations.ps1` 也是写入两种 CLSID 和扩展名绑定的来源，还会改打开命令、图标及其它文件关联，不是仅清理缩略图的等价入口。

这些脚本不是注册事务：后续阶段失败时不补偿已经修改的 COM/关联项，也不保存并恢复原有 handler。ServiceHost 以脚本进程退出码形成结果，`regsvr32` 或定向 `taskkill` 非零会中断，但缓存删除使用忽略错误策略，成功响应不证明缓存已删净或新缩略图已生成。源码脚本还存在上述 Debug/Release 和双后缀共用 RAW 的差异；切换入口前应核对实际绑定及制品路径，不能假设它们相互对称回退。

## 失败语义与定位

`GetThumbnail(cx=0)` 返回 `E_INVALIDARG`；无数据、头部/数据读取失败、Mat 为空或不能创建位图返回 `E_FAIL`，`phbmp` 默认是空指针。常规托管异常会记录后转换为 `E_FAIL`；`S_OK` 仅表示本次位图已生成，不证明 Shell 缓存、注册路径或原图数据正确。

`ShellLog` 独立写入运行该 COM 宿主账号的 `%APPDATA%/ColorVision/Log/ShellExtension.log`，不是主程序 log4net 面板。追加日志失败会被吞掉，空日志不能证明 provider 没有被调用；静态初始化中的目录创建位于日志方法的 `try` 之外，也不能承诺任意日志目录故障都会被安全忽略。代码中的 HRESULT 捕获同样不是对 native 崩溃或所有资源耗尽的隔离保证。

定位顺序是核对当前扩展名 CLSID 和 comhost 路径/位数，再看对应 provider 的初始化、头部、数据及 Mat 日志。尤其 `.cvcie` 出现异常颜色时，先判断是否被源码注册脚本绑定到 RAW provider；在已授权的隔离环境里分别验证已知有效 RAW 和 CIE 样例，不能用任意文件的偶然缩略图证明格式兼容。

## 验证入口与缺口

注册、Explorer 和 COM surrogate 装载需在隔离环境验收。

需独立授权后验证的项目包括：成功/失败后的句柄释放；损坏、超大及异常通道输入；CIE X 平面与 RAW 显示；当前 comhost/native 依赖装载；源码与 ServiceHost 两条注册链；部分失败后实际注册表状态、缓存和 DLL 锁。注册可能修改机器关联、终止进程和删除用户缓存，本页不把执行脚本列为无副作用的“检查命令”。
