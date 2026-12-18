# cvColorVision

ColorVision 的供应商 native 绑定层，通过 P/Invoke 提供相机、光谱仪和源表等设备接口。设备服务、模板和流程编排由宿主负责。

## 包与运行前提

- 当前目标为 `net10.0-windows7.0`，原生运行资产提供 Windows x64。框架、包版本、DLL 和配置资源清单以 `cvColorVision.csproj` 为准。
- 运行需要匹配的 `cvCamera.dll` 及所调用功能的供应商 runtime、驱动和配置；只有主 DLL 或只有托管程序集并不充分。当前内部版不含本地 OLED 接口，不依赖或交付 `cvoled.dll`、`cudart64_12.dll`。项目从 `DLL/scgd_internal_dll/` 复制并打包现成输入，不在这里构建供应商 C++ 实现。
- 工程中全部供应商 DLL 的链接、构建/发布输出和 NuGet native 资产统一位于 `runtimes/win-x64/native/`。首次调用 `cvCamera.dll` 时，绑定层优先从托管程序集旁的该目录加载，并通过 `SetDllDirectoryW` 设置当前进程的 DLL 搜索目录，使旧 SDK 内部后续按名称调用 `LoadLibrary` 也能找到厂家依赖；不修改系统或用户的 `PATH`。兼容 NuGet 按 RID 发布时将 native 资产平铺到程序集旁的布局。宿主不要在相机运行期间覆盖此进程级搜索目录。
- `CVCommCore.*` / `MQTTMessageLib.*` 的当前源码类型编入 `cvColorVision.dll`，不会另生成同名 DLL；旧插件若引用独立程序集，仍须保留其匹配依赖，不能通过改名本 DLL 替代。
- Release 构建会检查高立通 x64 运行依赖是否齐全。托管构建或 NuGet 打包成功不证明设备可用、native ABI 全部兼容或许可证分支已验证。
- 当前内部版相机创建接口支持空配置路径，直接初始化 native 默认参数；默认交付不含 `cfg/sys.cfg`。显式文件参数仍保留兼容支持，运行时相机和校准参数继续通过 JSON 接口注入，须使用配套更新的 `cvCamera.dll`。
- 当前内部版不使用 `CameraAttribute.db`：读出模式保留相机 SDK 默认值，制冷能力由 SDK 查询，温控开关和目标温度来自相机配置；不交付 `cvTableList.dll` 和它使用的 `sqlite3.dll`。托管 SQLite 的 `SQLitePCLRaw` / `e_sqlite3.dll` 依赖继续保留。
- 句柄、缓冲区大小与释放顺序须按具体入口核对；接口混用 `int`、`bool`、`void`，不能套用统一的成功返回码，也不能把初始化状态码当新句柄。
- 当前应用的色彩校正和 POI 测量由 Engine 的本地 `opencv_helper.dll` 链路负责。图卡通过 Engine 的本地 TCP／串口或 MQTT 服务控制。创建相机使用 `CameraModel` 和 `CameraMode`。引用旧 `CameraType`、PG、相机配置、图像拆合、电机别名或句柄式 XYZ 采样接口的插件需要迁移并重新编译。
- 连接、采集、校准及源表输出可能改变真实设备状态。文档示例和接口存在不构成操作授权；不得为验证文档而连接硬件或执行这些调用。

## 源码知识入口

- [cvColorVision 绑定契约](../../docs/04-api-reference/engine-components/cvColorVision.md)：当前源码入口、返回值边界、打包输入与外部许可证构建约定。
- [Engine 设备与服务](../../docs/04-api-reference/engine-components/device-service-chain.md)：设备资源和远端服务的装配职责。
- [原生集成与构建前提](../../docs/02-developer-guide/engine-development/opencv-integration.md)：native 依赖、工具链与部署边界。

本 README 会作为 NuGet 包说明放入包根目录；上述相对链接用于源码仓库，包内不保证包含 `docs/`。完整知识应在与包版本匹配的源码中读取，不把当前网站或另一分支的说明当作该包的行为保证。
