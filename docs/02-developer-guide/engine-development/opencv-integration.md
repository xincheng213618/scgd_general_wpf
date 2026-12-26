---
knowledge_id: "engine.native-integration"
knowledge_type: "guide"
status: "current"
summary: "native ABI与HImage所有权、函数族返回值，以及helper构建和CUDA发布输入；路由校准Context与POI原生参考。"
aliases: ["新克隆构建为什么需要C++","OpenCVMediaHelper","opencv_helper.dll","opencv_cuda.dll","HImage","isDispose","HImage.Dispose","M_FindLuminousAreaV2","M_CalArtculation","M_CalibrationExecuteToV1","M_CalibrationGetLastError","M_CalibrationCacheReleaseV1","M_CalculatePoiBatchV2","opencv_helper API"]
code_paths: [".github/workflows/dotnet.yml","build.sln","Native/README.md","Native/opencv_helper/API_Documentation.md","UI/ColorVision.Core/ColorVision.Core.csproj","UI/ColorVision.Core/OpenCVMediaHelper.cs","UI/ColorVision.Core/OpenCVCuda.cs","UI/ColorVision.Core/HImage.cs","Native/opencv_helper/opencv_helper.vcxproj","Native/include/opencv_media_export.h","Native/include/custom_structs.h","Native/include/cuda_export.h","Native/opencv_helper/opencv_media_export.cpp","Native/opencv_helper/exports/calibration_export.cpp","Native/opencv_helper/exports/poi_export.cpp","Native/opencv_helper/exports/sfr_export.cpp","Native/opencv_cuda/opencv_cuda.vcxproj","Scripts/verify_native_contracts.py","Engine/ColorVision.Engine/Media/CVRawOpen.cs","Engine/ColorVision.Engine/Media/CVRawThumbnailProvider.cs","UI/ColorVision.Common/Interfaces/ThumbnailProviderFactory.cs","UI/ColorVision.Common/Interfaces/IThumbnailProvider.cs"]
related: ["engine.index","ui.core","ui.image-frames","engine.native-bindings","engine.file-io","algorithms.local-native-analysis","engine.opencv-helper-api","delivery.native-testing"]
---

# OpenCV 和 native 集成开发指南

本页说明当前仓库里 OpenCV/native 能力的真实边界。Engine 侧有 `cvColorVision` 这种设备 SDK / 算法 DLL 绑定层，UI/Core 侧有 `opencv_helper.dll` / `opencv_cuda.dll` 的 P/Invoke 包装，文件打开链路还包含 `.cvraw` / `.cvcie` 解析和缩略图。

`Native/README.md` 是可独立阅读的英文目录/构建风险入口；[opencv_helper API 参考](../../04-api-reference/engine-components/opencv-helper-api.md)维护英文函数正文，包括校准 Context/共享缓存、POI V2、图像处理和 SFR。`Native/opencv_helper/API_Documentation.md` 保留随源码使用的 ABI/资源前提与正文入口，完整参考可在文档站按函数名查询；它不是自动生成的全部导出清单。签名以对应头文件、实现和托管声明三者核对为准。ImageEditor 的 P2/FindLightBeads 调用与显示生命周期见[直接 native 分析](../../04-api-reference/algorithms/local-native-analysis.md)，不在本页复制整套算法契约。

## 当前分层

| 层级 | 目录或文件 | 职责 |
| --- | --- | --- |
| 设备 SDK 绑定 | `Engine/cvColorVision/` | 相机、光谱仪、传感器、OLED 算法、MQTTMessageLib 数据类型和 native DLL 入口 |
| UI/Core native 包装 | `UI/ColorVision.Core/` | `HImage`、`OpenCVMediaHelper`、`OpenCVCuda`、`ImageCompute`、native 日志桥 |
| 文件解析和展示 | `Engine/ColorVision.Engine/Media/` | `.cvraw`、`.cvcie` 打开、缩略图、CIE 导出、鼠标探针和图像工具 |
| 测试工程 | `Test/opencv_helper_test/` | C++ 验证工程，覆盖经典 `M_FindLuminousArea` 和鲁棒 `M_FindLuminousAreaV2` |
| 文档入口 | [cvColorVision](../../04-api-reference/engine-components/cvColorVision.md)、[ColorVision.Core](../../04-api-reference/ui-components/ColorVision.Core.md) | 模块边界和 DLL 发布注意事项 |

## 首次拉仓与 native 构建前提

`UI/ColorVision.Core/ColorVision.Core.csproj` 按实际文件选择 `OpenCvHelperBinary`：解决方案构建使用 `$(SolutionDir)x64/Release/opencv_helper.dll`；单独构建优先 `Native/opencv_helper/x64/Release/opencv_helper.dll`，其次仓库 `x64/Release/opencv_helper.dll`。缺少 helper 时设置 `UseProjectReference=true`，加入 `Native/opencv_helper/opencv_helper.vcxproj`，并要求 Release/x64。

这两个 helper 候选不是随 Git 跟踪的预编译输入；干净拉仓不能假设只需 .NET SDK。需要可用的 Visual Studio C++ 工具链及项目声明的 OpenCV/SDK 依赖，在 Visual Studio Developer PowerShell 中完成相应 native 构建，再构建托管项目；以 `Native/AGENTS.md` 和 vcxproj 为准，不通过关闭引用或遗漏 DLL 来让构建表面通过。

CUDA 是另一条边界：Core 通过 `OpenCvCudaBinary` 无条件打包 DLL；解决方案构建使用 `$(SolutionDir)x64/Release/opencv_cuda.dll`，单独构建优先 `Native/opencv_cuda/x64/Release/opencv_cuda.dll`，最后回退仓库跟踪的 `x64/Release/opencv_cuda.dll`。检查器核对这三条 Release/x64 选择规则，并继续校验输出与跟踪 DLL 的字节一致性。不执行 CUDA 路径不等于允许缺少这个构建/发布输入。

### 托管与原生 OpenCV 版本边界

托管图像处理使用同一版本的 `OpenCvSharp5`、`OpenCvSharp5.runtime.win` 和 `OpenCvSharp5.WpfExtensions`，共享组件面向 .NET 10。主程序、官方插件和客户项目须一起重新构建，不能混用 4.x 与 5.x 的托管程序集或 `OpenCvSharpExtern.dll`。本地 helper 和 CUDA DLL 使用 OpenCV / opencv_contrib 5.0.0；Release / Debug 的头文件、导入库和运行库以 `packages/OpenCV.*.x64.props` 为准，Core 也从 Release 属性表取得打包清单。

共享 OpenCV 属性表默认使用 C++17；`opencv_helper` 和 `opencv_cuda` 项目使用 C++20。`opencv_cuda` 通过 `OpenCVCudaLanguageStandard=c++20` 让 Debug / Release x64 的 CUDA 编译显式传入 `--std=c++20`，与 MSVC 的语言标准保持一致。当前依赖使用 MSVC v145 构建，目录为 `packages/opencv/x64/vc18/`。OpenCV 5 将 `calib3d` 拆为 `calib`、`geometry`、`stereo` 等模块，将 `features2d` 政名为 `features`，圆点/棋盘格检测归入 `objdetect`；几何函数须显式包含 `opencv2/geometry.hpp`，不能依赖 `opencv.hpp` 间接引入。

第三方 OpenCV 构建启用共享库、非自由算法、SSE3 基线及 SSE4.1 / SSE4.2 / AVX / FP16 / AVX2 / AVX512 分派、IPP、OpenCL、FFmpeg、DirectShow 和 Media Foundation。OpenCV 本身关闭 CUDA。构建 OpenCV 5 时，通过 `CMAKE_PREFIX_PATH` 提供静态 OpenEXR 3.4.16 / Imath 3.2.2，并匹配 Release / Debug CRT。

`opencv_cuda.dll` 支持 Turing（GTX 16 / RTX 20）及更新 GPU。Debug / Release x64 使用 MSVC v145、CUDA 13.4 和静态 cudart，遵循既有 ABI。MSVC 14.52 标准库要求 CUDA 13.4 或更新版本。CUDA 13.x 的驱动兼容基线为 R580，PTX/JIT 还须匹配实际工具链。GPU 验收按目标驱动、设备和输入数据进行。 [MSVC 标准库版本与 CUDA 要求](https://github.com/microsoft/STL/wiki/Macro-_MSVC_STL_UPDATE) · [NVIDIA CUDA 兼容说明](https://docs.nvidia.com/cuda/archive/13.4.2/cuda-toolkit-release-notes/index.html#cuda-driver)

两侧共享 `opencv_videoio_ffmpeg500_64.dll`。运行时内容校验从实际 NuGet 解析结果及 C++ 属性表分别定位依赖，仅在同名文件的 SHA-256 完全一致时复用一份文件；内容不同或源文件缺失仍阻止交付。相机原生库和旧相机 SDK 由另一条链路加载 `opencv_world401.dll`，随包提供关闭 IPP 的 4.0.1 精简版，保留现有的运行库名称和安装路径。

两侧通过 `HImage` 的尺寸、位深、通道、步长和像素指针交换图像，不传递 `cv::Mat` 对象、OpenCvSharp 原生对象句柄或 C++ 容器。更换 C++ 版本须单独验证 ABI、校准结果和部署依赖。OpenCV 5 调整了最近邻缩放及仿射、透视、重映射插值，升级后这些算法的结果不保证与 4.x 逐像素一致，数值验收应使用实际输入及所属算法契约。

### OpenCV 4.0.1 与 KB 的兼容性 {#opencv401-kb}

`Engine/cvColorVision/cvColorVision.csproj` 将 `DLL/scgd_internal_dll/opencv_world401.dll` 复制到 `runtimes/win-x64/native`。相机、光谱、MTF 和 [KB](../../04-api-reference/projects/project-kb.md#kb-算法本地执行) 可能在同一进程中使用这个文件。KB 的 `CVAlgorithm.dll` 依赖 `cvOled.dll`，后者按名称导入 `cv::inpaint`。裁掉 `photo` 会导致其他设备先加载 OpenCV 后，KB 加载时报 `0x8007007F`。即使插件目录有完整版，同名的已加载模块仍可能先被选用。

重建时取 [OpenCV 4.0.1 源码](https://codeload.github.com/opencv/opencv/zip/refs/tags/4.0.1)，ZIP 的 SHA-256 为 `B79CCDC4797A959C5AB17249A8A302C066248AE070E4D7010E2D77A625FDB30A`。使用 MSVC v145、CMake 4.3、Ninja、Release x64。移除 `3rdparty/openexr/IlmImf/ImfAttribute.cpp` 中 `NameCompare` 对已弃用的 `std::binary_function` 的继承，保留比较实现。配置要点如下。

- 使用共享库和 `BUILD_opencv_world=ON`，`BUILD_LIST=world,core,imgproc,imgcodecs,calib3d,highgui,videoio,photo`，`CMAKE_POLICY_VERSION_MINIMUM=3.5`。
- 关闭 IPP、FFmpeg、预编译头、测试、性能测试、示例、应用、Java 与 Python 绑定。启用 OpenCL、MSMF 和 DShow。
- 设置 `CPU_BASELINE=SSE3` 和 `CPU_DISPATCH=SSE4_1,SSE4_2,FP16,AVX,AVX2`。构建 `opencv_world`，用 `dumpbin /exports` 对照原版具名导出，用 `dumpbin /imports:opencv_world401.dll` 对照随包原生库和本机 KB、MTF 插件的实际导入。分别验证设备先用和 KB 先用的顺序。

## 修改落点

| 需求 | 首选落点 |
| --- | --- |
| 新增相机、光谱仪、传感器 SDK 导出 | `Engine/cvColorVision/` 对应 wrapper |
| 新增图像处理函数给 WPF 调用 | `UI/ColorVision.Core/OpenCVMediaHelper.cs` 或 `OpenCVCuda.cs` |
| 新增 `.cvraw` / `.cvcie` 打开或缩略图行为 | `Engine/ColorVision.Engine/Media/` |
| 调整亮区、伪彩、SFR、白平衡等 helper 行为 | native `opencv_helper.dll` 和 `UI/ColorVision.Core` 签名一起核对 |
| 调整 CUDA 融合 | `opencv_cuda.dll`、`OpenCVCuda`、`ImageCompute` |
| 验证 native helper | `Test/opencv_helper_test/` |

## P/Invoke 维护规则

- C# 签名必须和 native 导出保持一致，包括 calling convention、字符串编码、结构体布局和内存释放方式。
- `HImage` 不自动说明拥有像素：须区分拥有与借用，调用失败时也清理已分配的拥有型输出。
- 返回 `IntPtr` 字符串的 helper 要确认是否需要调用 `FreeResult()`。
- `M_FindLuminousAreaV2` 返回正数只表示成功生成了 JSON；业务成功还必须检查 JSON `Success`。其 native 角点为 ROI 局部坐标，统一托管包装会转换为整图坐标。
- x64 是主交付目标，native DLL、测试工程和主程序平台要一致。
- `opencv_helper.dll`、`opencv_cuda.dll`、OpenCV runtime 和项目输出目录要一起验证。
- 不要把 `cvColorVision` 写成纯托管算法库，它主要是 native 能力绑定层和消息数据类型集合。

### HImage 布局和释放

当前 `Native/include/custom_structs.h` 使用 `pack(push, 8)`，`UI/ColorVision.Core/HImage.cs` 使用 `Pack = 8` 和 `[MarshalAs(UnmanagedType.I1)]`。x64 结构大小32字节，`isDispose` 偏移20、`pData` 偏移24；原生静态断言覆盖标准布局、1字节bool和各字段偏移。不要从旧示例恢复 `Pack=1` 或省略bool封送约束。

公共转换层 `HImageToMatView` 将 depth 8/16/32/64 分别解释为 `CV_8U` / `CV_16U` / `CV_32F` / `CV_64F`，接受 `1..CV_CN_MAX` 通道；32/64表示浮点而非整数。这是转换层支持范围，不保证每个算法接受全部格式组合。

输入 rows/cols 须为正且 `pData` 非空。`stride=0` 按 `rowBytes=cols*channels*(depth/8)` 紧密排列，正 stride 须至少为 rowBytes，负值无效。该函数创建共享像素视图，不复制缓冲；元数据和溢出检查不验证实际分配容量。调用者仍须保证从 `pData` 起至少有 `(rows-1)*step+rowBytes` 可访问字节（step 为正 stride，否则取 rowBytes），并保持原缓冲有效。

名字 `isDispose` 容易误读：`Dispose()` 仅在指针非空且 `isDispose=false` 时调用 `FreeCoTaskMem`；true表示此处不释放的借用缓冲，原持有者须保证调用期间有效。结构复制不会复制像素或创建第二份所有权，不能对两个拥有型副本各释放一次。输出从分配到拷贝/消费完成应放在 `try/finally` 生命周期内，既不能只在成功分支释放，也不能在 `Dispose()` 后再次手工释放同一指针。

托管租约、位图复制和缓存失效见[图像帧生命周期](../../04-api-reference/ui-components/image-frame-lifetime.md)，本页不复制其托管持有与释放契约。

### 返回值必须按函数族解释

| 入口族 | 判据与源码 |
| --- | --- |
| 常见图像处理 | 多数以0成功；`opencv_media_export.cpp` 的 `GuardIntExportImpl` / `GuardHImageExportImpl` 传播函数结果，并将JSON/OpenCV/标准/未知异常映射到−4/−5/−6/−7，不能只处理−1 |
| 校准 Context | `exports/calibration_export.cpp` 的变更/执行用 `M_CALIBRATION_OK=1`；`M_CalibrationGetLastError` 返回含终止符的所需UTF-8字节数，`M_CalibrationGetItemCount` 返回数量，不能统一按1判断全部查询 |
| POI batch | `exports/poi_export.cpp` 用 `M_POI_OK=1`；`M_CalculatePoiBatchV2` 在借用CIE输入上计算并写调用者输出数组，不转交整图内存 |
| JSON检测 / 焦点评分 | 正JSON长度只证明分配了结果，还须解析业务成功/拒绝；`M_CalArtculation` 返回原始评分，输入准备失败、非有限结果或 guard 捕获异常返回 `-1.0`，须先排除此失败哨兵。0可为有效分数，不能套0成功或归一化阈值 |
| SFR | `exports/sfr_export.cpp` 使用自身参数/图像/计算及异常码，不套common export表 |

相机、文件和流程调用 `LocalCalibrationCacheManager.Prepare(files, templateName)` 准备有序资源，再用 `plan.Apply(frame, output)` 选择校正 RAW、整帧 Y／XYZ 或按需测量。图像尺寸、曝光与传感器 ROI 按帧取得，同一模板可复用。原生层通过 `M_CalibrationExecuteFrameV2` 执行。只读 RAW 兼容入口为 `M_CalibrationExecuteToV1`，共享缓存释放入口为 `M_CalibrationCacheReleaseV1`，整帧 POI 入口为 `M_CalculatePoiBatchV2`。缓冲区与各测量路径见 [API 参考](../../04-api-reference/engine-components/opencv-helper-api.md)。

## 为什么仓库单独跟踪 `opencv_cuda.dll`

`x64/Release/opencv_cuda.dll` 是有意保留的第一方发布输入，不是误提交的普通构建产物。标准 GitHub Windows runner 不保证具备 `opencv_cuda.vcxproj` 所需的 CUDA 13.4 与受支持的 Visual Studio 集成，当前 `build.sln` 也不编译该 CUDA 项目。托管构建、NuGet 打包和本地发布因此从这个固定路径取得已审核的 DLL，避免普通构建环境必须安装 CUDA 工具链。源码的编译标准或工具链升级不会自动替换该跟踪 DLL；替换仍需完成 ABI / GPU 验收。

不要因为 `x64/` 已在忽略规则中就直接删除该文件。只有同时满足以下条件后，才能移除 Git 中的 DLL：

- GitHub Actions 能在选定的干净 Windows runner 上提供受支持的 CUDA/C++ 工具链并生成 DLL，再构建托管解决方案。
- Actions 只缓存生成的 DLL，并以 CUDA 源码、共享 ABI 头文件、CUDA/OpenCV 属性表、OpenCV 导入库和工具链版本共同生成缓存键。
- 缓存缺失或被清理时必须自动执行真实 CUDA 编译，缓存不能成为 DLL 的唯一来源。
- 本地 `Scripts/release.bat` 流程能够自行编译或获取同一制品，不再依赖仓库中的兜底文件。
- 新生成的 DLL 通过现有 ABI/打包检查，并在带 NVIDIA GPU 的环境完成烟雾测试。

当前 `.github/workflows/dotnet.yml` 使用 `windows-latest`，构建 `build.sln` 后执行静态 native 契约和 DLL 传播检查；它不构建 CUDA 项目。上述条件用于替换现有发布输入，满足远端构建、本地发布及 GPU 验收前，保留跟踪的 DLL。

### CUDA 检查器证明什么

`Scripts/verify_native_contracts.py` 将CUDA头文件/托管声明的返回值、参数、调用约定、DLL名称、HImage AMD64布局和native日志delegate，与被审核的跟踪DLL及其传播字节一起核对。CUDA导入要求显式 `CharSet.Ansi`，JSON字符串参数还须显式标注 `[MarshalAs(UnmanagedType.LPUTF8Str)]`；检查器解析并核对参数封送标注，缺失或改为ANSI/UTF-16均拒绝。可能改变P/Invoke默认值的module级属性会被拒绝。导出分支须为 `__declspec(dllexport)`，Release/x64须定义 `OPENCVCUDA_EXPORTS`。

头文件声明的业务导出全部必需，未知导出会阻止交付。`NvOptimusEnablementCuda` 是允许存在的历史 CUDA 自动导出，新 DLL 不必提供；当前 CUDA 13.4 构建不带此符号。该兼容规则同时覆盖带符号的历史 DLL 和不带符号的新 DLL，ABI 签名、结构布局及传播字节仍分别严格核对。

默认模式在Visual Studio环境中求值真实Release/x64的 `ClCompile` / `CudaCompile` 项及CUDA host定义：创建唯一临时project/probe和隔离输出目录，在消费边界捕获项并于编译器运行前移除，结束后清理临时文件。不运行cl/nvcc、不加载DLL、不需要GPU，但缺少匹配CUDA BuildCustomizations时仍失败。它会创建临时文件、运行MSBuild求值，不是仅阅读Markdown。

普通Windows CI使用 `--static-native-project-only`：仍核对源码、项目XML、PE导出和包传播字节，但明确未验证求值后的MSBuild元数据，不能替代默认发布环境门禁。PE导出表不包含C参数类型；严格源码契约加字节一致性也不能证明任意替换DLL确由当前源码编译，新DLL仍须真实CUDA构建与ABI/GPU烟雾验收。

发布链另核对运行目录和完整更新 ZIP 中的 CUDA 字节。

## `.cvraw` / `.cvcie` 链路

| 入口 | 说明 |
| --- | --- |
| `FileCVCIE` | 读取 CIE/RAW 文件头和图像数据 |
| `CVRawOpen` | 在图像编辑器中打开 `.cvraw`，提供 CIE 探针和图形工具 |
| `CVRawThumbnailProvider` | 为 `.cvraw` / `.cvcie` 生成缩略图 |
| `ColorVision.ShellExtension` | Windows Explorer 缩略图扩展，独立打包和注册 |

应用内可通过 `ThumbnailProviderFactory` 查找 `IThumbnailProvider`。Engine 的 `CVRawThumbnailProvider` 从同一次磁盘读取返回冻结缩略图和原图尺寸，跨调用最多同时解码两张。排队可取消，已开始的同步调用退出并释放资源后才归还名额。只读映射不可用时从同一文件读取。三通道 CVCIE 校验完整 XYZ 后只使用内嵌 X。Float32 先按全图范围分块转成 8 位，再做面积缩放。大型 8 位和 16 位像素只在垂直倍率与行带边界可精确表示时并行缩放。[Explorer 缩略图](../../04-api-reference/engine-components/ColorVision.ShellExtension.md)由独立的 Shell 扩展提供。

修改文件格式时，要同时验证主程序打开、缩略图、导出、ShellExtension 和旧文件兼容。

## 验证命令

```powershell
dotnet build UI/ColorVision.Core/ColorVision.Core.csproj -c Release -p:Platform=x64
dotnet build Engine/cvColorVision/cvColorVision.csproj -c Release -p:Platform=x64
```

以上命令构建托管包装及依赖，不执行原生测试。helper 的工具集、Debug/Release 映射、专项 CLI、DLL 与样本前提统一见[原生 helper 测试与调试](./native-testing.md)。供应商 `cvColorVision` 的设备/API 验收仍按其模块契约进行，不能由 helper 回归覆盖。

如果当前机器没有所需 C++ 工具集或 OpenCV native 依赖，记录具体缺项和未运行范围；本地构建与发布/上传分开进行。

## 验收清单

| 项目 | 验收方式 |
| --- | --- |
| P/Invoke 签名 | Debug/Release x64 都能加载 DLL，没有 `BadImageFormatException` 或入口点缺失 |
| 内存 | 连续处理多张图，进程内存不会持续单向增长 |
| 图像结果 | 输出尺寸、通道、位深、stride 和颜色顺序正确 |
| 文件打开 | `.cvraw` / `.cvcie` 能打开、缩略图能生成、旧文件不崩溃 |
| 算法 helper | `M_FindLuminousArea` / `M_FindLuminousAreaV2` 的 native 测试、托管解析和真实 DLL 联调通过；错误码、拒绝原因和结果 JSON 可解释 |
| 打包 | 主程序、插件或项目包输出里包含需要的 native DLL 和 runtime |

## 相关文档

- [cvColorVision](../../04-api-reference/engine-components/cvColorVision.md)
- [ColorVision.Core](../../04-api-reference/ui-components/ColorVision.Core.md)
- [ColorVision.ShellExtension](../../04-api-reference/engine-components/ColorVision.ShellExtension.md)
- [测试与验证](../testing.md)

## 验证入口与缺口


真正的 native 与 clean package 检查需要 Visual Studio C++ 工具链和真实 DLL；静态文档检查不能证明 ABI、CUDA/GPU 或设备 SDK 运行成功。
