---
knowledge_id: "delivery.android-operations"
knowledge_type: "topic"
status: "current"
summary: "Android原生运维入口、现场HTTPS与固定签名中继的职责边界；连接、可见证据和操作授权不能互相替代。"
aliases: ["AndroidWebViewApp","Android运维伴侣","现场运维","OperationsActivity","AppNavigationPolicy","OperationsTriagePresentation","OperationsRelayPolicy","OperationsPinnedTlsPolicy"]
code_paths: ["AndroidWebViewApp/README.md","AndroidWebViewApp/app/build.gradle","AndroidWebViewApp/app/src/main/AndroidManifest.xml","AndroidWebViewApp/app/src/main/res/xml/network_security_config.xml","AndroidWebViewApp/app/src/main/java/com/colorvision/xcviewer/MainActivity.java","AndroidWebViewApp/app/src/main/java/com/colorvision/xcviewer/AppNavigationPolicy.java","AndroidWebViewApp/app/src/main/java/com/colorvision/xcviewer/OperationsActivity.java","AndroidWebViewApp/app/src/main/java/com/colorvision/xcviewer/OperationsTriagePresentation.java","AndroidWebViewApp/app/src/main/java/com/colorvision/xcviewer/OperationsRelayPolicy.java","AndroidWebViewApp/app/src/main/java/com/colorvision/xcviewer/OperationsPinnedTlsPolicy.java","AndroidWebViewApp/app/src/main/java/com/colorvision/xcviewer/OperationsWatchService.java","AndroidWebViewApp/app/src/main/java/com/colorvision/xcviewer/OperationsWatchPolicy.java","AndroidWebViewApp/app/src/main/java/com/colorvision/xcviewer/AndroidUpdateClient.java","AndroidWebViewApp/app/src/main/java/com/colorvision/xcviewer/AndroidUpdatePolicy.java","UI/ColorVision.UI.Desktop/Operations/OperationsSecureHostService.cs","UI/ColorVision.UI.Desktop/Operations/OperationsSecureApiRouter.cs","UI/ColorVision.UI.Desktop/Operations/OperationsRelayClientService.cs","Web/Backend/routes/operations_relay.py","Web/Backend/services/operations_device_relay.py"]
related: ["delivery.backend"]
---

# Android 运维伴侣

`AndroidWebViewApp/` 是当前原生 Android 现场运维客户端，不是通用 WebView 容器。当前不提供下载站页面、任意网址输入或通用远程命令入口。本主题负责当前入口、通道与能力边界；`AndroidWebViewApp/README.md` 保留独立构建说明和安全细节。

## 启动与源码入口

`AndroidManifest.xml` 的 launcher 是 `MainActivity`。它按配对资料和目标页经 `AppNavigationPolicy` 路由到 `OperationsActivity`；未配对时保留安全扫码引导。当前四个一级目的地是“概览 / 问题 / 工具 / 设置”。

`OperationsActivity` 负责组装原生页面和协调导航、生命周期。配对、前台连接、实时监控、问题中心、现场与中继作业以及证据读取由各自的页面或控制器负责。异步读取和操作确认捕获本次使用的电脑与配对版本，页面取消和切换由各功能的生命周期处理。

问题中心支持工具栏刷新和下拉刷新。刷新失败时保留本次打开页面后已取得的证据，并提供原地重试。请求绑定当前页面、电脑和连接通道，离开页面或切换电脑后，旧回包不会更新当前证据或问题徽标。

桌面端从设置中的“局域网控制”进入，`LanRemoteControlSettingsControl` 按“连接手机 / 设备管理 / 本机确认 / 网络设置”组织操作，随应用语言显示简体中文、英文或繁体中文。先安装移动版，再启用安全通道并扫码，最后核对设备名称并在“设备管理”批准。配对码有效期两分钟且只能提交一次；页面显示有效时间，过期或已提交后提示重新生成或审核设备。网络设置保留 HTTP 监听端口与只读的安全 HTTPS 端口，二维码始终指向安全通道；切换配对地址或重启监听后重新生成二维码。设备权限、作业共签和支持会话同意仍由各自现有门禁决定。

手机在提交前保存查询原申请所需的信息。启动页、设置和“电脑与连接”的“继续配对”只查询原申请；手动暂停也会保留。二维码有效期控制首次提交，已到达电脑的申请可在二维码过期后查询。若电脑端不再保留申请，需要扫描新码。收到批准后，手机先用原设备密钥完成一次签名直连读取，再保存配对档案。手机的待确认记录只包含申请标识、设备和固定证书连接信息及检查状态。

`app/build.gradle` 是 Android 构建事实来源：Java 17、compile/target SDK 36、Build Tools 36.0.0、最低 API 23，应用 ID 为 `com.colorvision.xcviewer`。Release 任务要求有效本地签名配置。Android Studio/Gradle 同步可能下载依赖，构建写产物，Run 会安装并运行手机应用；签名、安装和发布不是文档检索验证步骤。

`OperationsWatchService.start` 与 `onStartCommand` 检查配对和用户守护开关；前台页面退出不等于后台守护停止。Manifest 声明 connected-device 前台服务和开机/更新接收器。`OperationsWatchPolicy` 定义健康检查 60 秒、失败退避 30 秒至 5 分钟；这与页面前台的详细观察不是同一个生命周期，也不保证 Android 系统一定持续调度。

## 现场通道与固定中继

| 边界 | 实际入口与责任 |
| --- | --- |
| 现场直连 | 手机使用短时二维码配对、固定电脑 HTTPS 证书和设备密钥签名；桌面 `OperationsSecureHostService` 提供安全监听，`OperationsSecureApiRouter` 处理 `/ops/v1` 配对与受认证请求 |
| 手机固定中继 | `OperationsRelayPolicy` 限制为 `AppNavigationPolicy.FIXED_SERVICE_ORIGIN` 和 `/api/ops/v1/device-relay/`；使用已配对设备签名请求与电脑签名快照/回执，不让用户选择中继地址 |
| 桌面与 Web 后端 | `OperationsRelayClientService` 上传签名主机快照与配对清单、轮询手机提交的任务、上传签名回执；`Web/Backend/routes/operations_relay.py` 和 `OperationsDeviceRelayService` 接收、验证并转交有界协议。Web 存储或转交成功不等于桌面执行成功 |
| 应用更新 | `AndroidUpdateClient.check` 从固定服务读取 `/api/android/update`；`AndroidUpdatePolicy` 负责 URL 构造、同源和发布格式校验。Client 再检查下载长度、摘要、包名、版本和安装签名，最后由用户操作进入系统安装器 |

固定更新/中继源目前为 `http://xc213618.ddns.me:9998/`，不能与现场 HTTPS 通道混为一谈。`network_security_config.xml` 默认禁止明文，但域名例外包含 `xc213618.ddns.me` 的子域名；实际更新/中继客户端另外限制精确主机、端口和路径。签名校验不等于该 HTTP 传输通道已经加密。

前台连接、后台守护与巡检按每台电脑保存的偏好选路。签名中继快照过期时，先尝试固定证书的现场直连。直连不可用时仍可显示上次签名状态，页面标记更新过期。已有直连或新鲜签名中继只提供基础状态时，守护和巡检将该电脑记为在线、摘要不可用，并保留已有的运维提醒和证据。

只有固定电脑证书的直连返回 HTTP 401 和精确的 `unknown_or_revoked_device`，才将该配对版本标记为失效。中继未确认授权、证书校验失败或连接超时都会保留配对，可从“连接恢复”立即重试。切换页面或电脑后，旧探测结果不会接管当前页面。

后端同时存在使用 API key 的 Web 运维路由和设备签名中继路由，不应把两者的凭据/授权模型互换；Android 已配对设备不是凭插件市场登录状态取得电脑控制权。插件市场存储和服务启动另见[插件市场后端](./README.md)。

手机在“工具 → 最近远程请求”可查询当前电脑最近一次已取得编号的中继请求。提交记录绑定发起时的电脑与本机配对版本。离开作业页或将应用退到后台会停止该页自动查询，中继已收到的请求仍可等待电脑领取或返回回执。手动“查询回执”只读取原作业，受理和执行结果以电脑签名回执为准。远程加密快照取得有效回执后，可打开并预览，手机显示预览后再确认消费。

远程诊断由手机明确确认提交，现场人员在 Windows 的“局域网控制 → 本机确认”批准或拒绝。手机通过“查询回执”查看签名结果。生成后的“查看现场作业”通过配对的局域网 HTTPS 精确读取本次作业及诊断包是否仍可下载，无需切换连接偏好。下载由用户单独确认，仍走原有直连下载接口，核对 24 小时有效期、2 MiB 上限和 SHA-256。中继只转发状态回执，等待或失败详情不显示旧版回执中的作业编号。

## 可见能力不等于操作许可

`OperationsTriagePresentation.isSupportedAction` 与 `OperationsActivity.runTriageAction` 共同给出当前排障动作边界：事件、主窗口显示、审批、服务、设备、消息通道、失败证据、性能、应用详情，以及 MQTT 重启与消息通道恢复。未知 action 不执行；不是由服务端随意下发 URL、命令或服务名。

`OperationsRelayPolicy.isAllowedTaskCapability` 另限定中继可提交的能力，例如窗口操作、消息恢复、MQTT 重启、取消检测、应用重启、诊断与主窗口快照；它不是排障页面 action ID 的同一张表。具体动作继续检查能力是否开放、签名状态是否新鲜、检测是否活动等条件，并要求相应用户确认。能打开详情或显示“在线”不能证明维护允许，也不能把请求已受理当作作业完成。

诊断包、快照、恢复或重启是会触发电脑动作和可能写文件的操作；支持会话还需要电脑端本机同意。它们不是任意桌面、命令、文件或设备控制通道。不要以排查文档或检查连通性为由自动申请作业、下载证据、撤销配对或重启服务。

## 定位与验证边界

- 入口/导航不符：先查 `MainActivity`、`AppNavigationPolicy` 与保存的配对状态，而不是从目录名推断 WebView。
- 直连失败：查固定证书、配对和请求认证；中继失败：另查固定 URL 策略、签名与快照新鲜度，不用停留在“网络能通”。
- 动作缺失或禁用：查当前通道的 capability 与页面 action 的不同白名单、运行状态及确认条件；旧日志、旧快照与旧版本 README 均不直接授权操作。

本主题不是 Android/桌面/后端全部运维 API 的完整安全审计。实际手机权限、系统后台限制、配对撤销、证书轮换、跨网络切换、更新签名和真实作业回执仍需分别取得授权后专项验收，不能由文档构建替代。
