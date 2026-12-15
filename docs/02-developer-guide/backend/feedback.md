---
knowledge_id: "delivery.backend-feedback"
knowledge_type: "topic"
status: "current"
summary: "反馈提交按服务端账号归属，普通用户只读本人记录，研发只读账号/API key可下载全部诊断附件，管理员独立更新状态；新目录使用北京时间和机器标识。"
aliases: ["反馈收件箱", "我的反馈", "Feedback Inbox", "反馈上传", "反馈断点续传", "X-Feedback-Upload", "FeedbackUploadClient", "feedback:read", "feedback:manage", "feedback_attachment_download", "download_feedback.ps1", "ownerUserId", "machineName", "serverReceivedAt", "feedback.json", ".admin.json", "反馈设备", "scope=own", "feedback-devices"]
code_paths: ["Web/Backend/feedback_service.py", "Web/Backend/services/feedback_uploads.py", "Web/Backend/services/feedback_admin.py", "Web/Backend/routes/public_api.py", "Web/Backend/routes/admin_api.py", "Web/Backend/services/permission_service.py", "Web/Backend/services/api_key_service.py", "Web/Frontend/src/pages/FeedbackPage.tsx", "Web/Frontend/src/services/admin.ts", "Scripts/download_feedback.ps1", "Scripts/configure_feedback.ps1", "UI/ColorVision.UI.Desktop/Feedback", "Web/Frontend/src/pages/PersonalFeedbackPage.tsx", "Web/Frontend/src/components/FeedbackSubmitter.tsx", "Web/Frontend/src/components/AccountFeedbackDevices.tsx"]
related: ["delivery.backend", "delivery.backend-auth", "delivery.backend-accounts", "delivery.artifact-delivery", "ui.desktop"]
---

# 反馈归属、查询与诊断附件下载

`POST /api/feedback` 把反馈保存到 Backend 制品根的 `Feedback/<机器标签>/<反馈目录>/`。反馈正文和附件仍以文件目录为事实源，SQLite 只保存账号、权限、API key 与审计，不替代反馈内容。`feedback_service.py` 负责提交，`feedback_admin.py` 负责目录投影、范围过滤、附件定位和状态 sidecar。

反馈目录在 **Backend 服务器**，不是提交客户端。应从服务启动输出确认当前 storage；不要在客户端安装目录推断服务端收件箱，也不要为升级本功能批量移动或改名旧目录。

## 提交与账号归属

提交支持分块会话和原有 multipart form。匿名旧客户端仍可提交；已登录数据库账号提交时，Backend 只使用已验证 Session 中的稳定 `user_id` 写入 `ownerUserId` / `ownerUsername`。客户端表单里的同名字段被忽略，`userName`、`machineName`、`machineInfo`、版本和客户端时间均是诊断信息，不是授权依据。

桌面反馈窗口直接匿名提交。Backend 仍兼容其他已登录客户端的 Session 归属，但 ColorVision 本地 RBAC 用户、Windows 用户名和机器名与 Web 账号不是同一身份，不能据此自动认领。

桌面附件使用分块会话，按服务器确认的附件净字节计算进度、速度和剩余时间。全部字节收到后等待保存，只有收到完成回执和反馈编号才显示 100%。纯文本沿用 `POST /api/feedback`。新提交首次创建会话遇到旧服务器的 404/405 时回退到原单次 multipart 请求，显示不定进度，超时 4 小时，无法续传。已建立的会话不自动回退。

| 字段 | 契约 |
| --- | --- |
| `message`、`userName`、`appVersion`、`machineInfo` | 每项最多 4000 字符 |
| `machineName` | 最多 255 字符；仅用于显示、筛选与安全目录标签 |
| `X-Update-Device-Id` / `updateDeviceId` | 可选。桌面端仅对官方服务的会话清单或原提交请求附带公开更新设备号，不随重定向转发，接口也接受表单字段 `updateDeviceId`。有效的 64 位小写十六进制编号保存在 `feedback.json.updateDeviceId`。缺失或无效时照常接收反馈。 |
| `clientSubmittedAt`、`diagnosticsCollectedAt` | 可选 ISO 8601，必须带时区，服务端归一为 UTC；未知时不从复制时间猜测 |
| 文件 | 每条反馈最多 10 个附件，净化后仍须有有效正文或附件 |
| 请求 | 原 multipart 接口不使用其他上传接口的 500 MiB 全局 `MAX_CONTENT_LENGTH` 上限。分块协议限制单次请求大小。代理或 WSGI 服务可能另有限制 |

附件名在净化后拒绝大小写变体的 `feedback.json`、`.admin.json` 及其内部临时命名空间。`feedback.json` 用同目录临时文件、flush/fsync 和 `os.replace` 完成。旧 multipart 接口失败时可能留下不完整的目录。

### 反馈断点续传

分块接口在请求头携带随机 32 字节的小写十六进制 `X-Feedback-Upload`，与创建时的账号归属一起校验。请勿记录或转发该值。分块请求不跟随重定向，也不生成云盘分享。现有 HTTP 通道仍是明文。

| 请求 | 语义 |
| --- | --- |
| `POST /api/feedback/uploads` | 创建或查询。JSON 清单至多 256 KiB，含原反馈字段和有序的 `files` 数组，每项含 `name`、`size`、`sha256`。同一键必须沿用相同清单 |
| `PUT /api/feedback/uploads` | 原始二进制块，必须声明长度和 `Upload-Offset`，按全部附件累计，单块不跨文件且至多 4 MiB。服务端同步文件并原子更新断点后返回 `offset`、`total`、`complete`。位置冲突返回 409 |
| `POST /api/feedback/uploads/complete` | 收齐后逐文件核对大小和 SHA-256，再把完整目录移入收件箱并刷新索引。成功返回 201、`complete=true` 和 `feedbackId`。重复查询或提交复用同一编号。校验失败返回 422 并重置断点 |

桌面首块 64 KiB，按确认耗时调整至 64 KiB–4 MiB。单块超时 60 秒，临时故障连续退避重试至多 5 次，每次先重新查询断点。服务端在制品根的 `.feedback-uploads` 暂存文件和回执，单进程内串行处理同一会话的写入。创建或查询时每小时至多清理一次超过 7 天未活动的记录。过期的未完成上传可从头开始；发起过最终提交后，客户端查询时带 `X-Feedback-Require-Existing: 1`，回执丢失且会话已清理时返回 410，先核对收件箱再决定是否重发。

## 目录名与时间口径

反馈编号与存放路径分离。API 使用原始 `feedback.json.feedbackId` 作为稳定编号，不能通过机器名推算身份或拼接磁盘路径。新提交以机器标签为一级目录，以接收时间和唯一后缀为二级目录；新记录的初始编号等于二级目录名：

```text
Feedback/<安全机器标识>/yyyyMMdd_HHmmss_BJT_<12位唯一后缀>/
```

日期时间明确使用北京时间 UTC+08:00，机器标签只保留 ASCII 字母、数字、连字符和下划线并限制长度；唯一后缀避免机器标签清洗或同秒提交碰撞。示例中的时间是 **服务端接收时间**，不是日志采集完成时间。`feedback.json.serverReceivedAt` 保留带偏移的 UTC 事实时间；页面明确按北京时间显示，筛选日期也按北京时间日界线转换为 UTC。

旧平铺目录仍可读取，升级本身不触发迁移。查询与附件定位只扫描旧平铺和“机器／反馈”两层，不递归扫描任意深度，不跟随符号链接或 Windows junction。相同稳定编号对应多个目录时拒绝详情和下载，避免误选另一台机器的附件。接收时间依次使用有效的 `serverReceivedAt`、`createdAt` 和目录名中的时间：含 `_BJT_` 的名称按北京时间解释，早期 `yyyyMMdd_HHmmss_<后缀>` 按 UTC 解释。全部缺失或无效则显示未知并排在最后，绝不使用文件或目录修改时间。比较前统一为 UTC，避免带不同时区的字符串排序出错。机器名优先读 `machineName`，旧记录可从形如 `机器名 / Windows...` 的 `machineInfo` 恢复；旧版客户端的新提交也使用这个机器名生成目录标签。恢复出的机器信息只用于展示和筛选，缺失显示“未知机器”。

仅当用户明确要求整理历史目录时，才将旧目录迁移到上述命名格式，并先保存完整新旧路径对照表、检查目标路径和重名。保留原唯一后缀，不改写附件或原始 `feedback.json`；其中的历史 `feedbackId` 始终是 API 使用的编号，移动目录不改变它。没有有效 metadata 的历史目录放入 `UNKNOWN`，保留原二级目录名作为编号，不猜测机器身份。完成后刷新索引，并核对文件数量、大小和原始 metadata。

提交成功后刷新 `Feedback/index.html`，提供按北京时间倒序排列的机器、提交版本、反馈编号和附件链接，可从共享目录直接打开、用 Ctrl+F 查找。索引更新失败记录警告，但不会把已经保存的反馈报告为上传失败。部署已有目录时可单独调用 `services.feedback_admin.write_feedback_index(storage)` 生成初始索引；它只替换派生索引，不改写原反馈及其 ID。

## 读取范围与权限

以下为不指定读取范围时的接口权限。

| 方法与路径 | 普通数据库账号 | `developer` / `feedback:read` API key | 管理员 |
| --- | --- | --- | --- |
| `GET /api/feedback` | 仅 `ownerUserId` 等于当前账号 | 全部，包括历史未绑定 | 全部 |
| `GET /api/feedback/<id>` | 仅本人 | 全部 | 全部 |
| `GET /api/feedback/<id>/attachments/<filename>` | 仅本人 | 全部 | 全部 |
| `PUT /api/admin/feedback/<id>/status` | 拒绝 | 默认拒绝 | 需要 `feedback:manage` |
| `PUT /api/admin/feedback/status` | 拒绝 | 默认拒绝 | 批量更新，需要 `feedback:manage` |

前台「我的反馈」在列表、详情和附件 GET 上指定 `scope=own`。服务端只接受已验证的数据库账号 Session，按 `ownerUserId` 限定本人记录，管理员和研发也相同。列表与详情不返回更新设备号，页面校验 `access.scope=own` 和 `can_manage=false` 后才展示。配置管理员、Basic 和 Bearer 不提供个人视图。

越权详情和附件统一返回 404，不能用 ID 或直链确认他人的记录是否存在。匿名读取返回 401，强制改密 Session 返回 `password_change_required`。撤销、禁用、版本不匹配的数据库 Session 会在请求前清除。缺少 `ownerUserId` 的记录只在全量范围显示「未关联账号」，客户端用户名另列。

`feedback:read` 是独立只读 permission/scope。`developer` 角色初始只有 `admin:access` 和 `feedback:read`；`feedback:manage` 自动包含 read，但普通 `user` 角色会保持 owner-scoped 访问，旧安装曾继承的反馈管理 grant 会被目录初始化移除。`admin:*` 仍满足管理接口。API key 目录只开放 `feedback:read`，无需给开发电脑完整管理员 key。

## 查询、统计与页面

列表支持 `status`、`query`、`machine`、`app_version`、`created_from`、`created_to`、`limit` 和 `offset`。时间边界必须是 ISO 8601；`created_to` 为排他上界。服务先按调用者归属、机器、版本和时间范围裁剪，再计算 summary、搜索、分页，所以普通用户不能从总数、状态统计、附件字节数或搜索结果推断其他账号数据。

目录投影在每个应用进程内缓存 15 秒。列表和统计请求读取同一份快照，复用其中的全量汇总和设备关联计数。按归属、设备、机器、版本或时间限定范围时，反馈汇总按实际范围计算。本进程提交反馈、更新状态或处理记录后立即使索引失效；其他进程或共享目录上的修改会在缓存到期后的下一次查询重建时可见。目录仍是事实源，重启只丢弃派生缓存，不迁移数据库或反馈。详情和附件下载继续即时检查原目录、归属与路径，不依赖列表缓存。`GET /api/feedback?view=summary` 沿用相同认证和筛选，只返回 `summary` 与 `access`，供后台概览使用。

`query` 最多 200 字符，匹配反馈 ID、客户端提交者、版本和前 160 字符问题摘要。`status=open` 表示未解决；前端“全部”会省略 status，不发送无效的 `all`。详情附件清单来自目录里的真实直接文件，不信任 metadata 的 `files`。默认详情为每个附件计算 SHA-256，供下载脚本校验；网页查看详情显式使用 `include_hashes=false`，仅读取附件名称、大小和修改时间。列表和状态更新也不读取大附件计算 hash。

### 关联设备更新记录

具备全量反馈读取范围和 `updates:history:read` 的后台用户，可以从「设备管理 → 客户端设备」查看同设备号反馈和完整机器名匹配的历史候选。选择「全部组件」时，带有效设备号的历史反馈会自动纳入列表，无需重新上传。只在反馈中出现的设备标为「仅有反馈」，点击名称直达反馈页签。机器名优先取更新记录，缺失时取该设备最近一次提供的有效反馈机器名。反馈上报版本只在反馈中展示，不能据此推断安装结果。

「无设备号的历史反馈」使用 `GET /api/admin/stats/update-devices?includeFeedback=true&view=legacy`，按完整机器名忽略大小写归组，可按机器名和显示名查询，按最近接收时间倒序分页。点击名称用 `legacy_machine` 打开对应反馈。分组包括已有同名设备的历史反馈，不计入设备总数。缺少有效设备号和可用机器名的记录仍可从收件箱检查。此视图要求上述两种权限，不支持组件或精确设备筛选。

反馈详情把提交时上报的程序版本和提交时间之前最近的主程序下载回执放在一起。缺少客户端提交时间时取服务端接收时间。

同一权限下，设备列表和详情通过 `includeFeedback=true` 读取 `feedbackSummary.machineDisplayName`。制品根的 `Feedback/机器备注.md` 是显示名的唯一来源，直接改表后刷新页面即可。UTF-8 表头依次为「机器名、客户、远程软件、远程设备代码、备注、信息记录日期、设备显示名」。只在末列填写适合后台显示的简称，远程代码和备注正文不会返回。按当前展示的完整机器名匹配，忽略大小写。同名设备共用简称，设备号和反馈计数仍独立。标题优先使用显示名，未填写时显示 Windows 机器名。两者都缺失时才用缩短的设备号占位，完整设备号可复制。

有全量反馈管理和设备更新记录读取权限的用户可在列表或详情点名称后的「编辑」，填写或修改设备显示名。`PUT /api/admin/update-devices/<device_id>/display-name` 要求 `machineName`、`previousDisplayName`（未设置时传 `null`）和 `displayName`（1–80 个可打印字符，排除竖线、尖括号、方括号和反斜杠）。保存时从设备记录核对机器名，在进程内加锁重读共享表。已登记的机器只改末列，未登记的机器追加一行，其余字段留空。文件缺失或格式异常时拒绝写入。原名称不符或替换前发现文件变化时返回 409，保留草稿以供核对。使用同目录临时文件原子替换，外部编辑器和其他进程不共享进程锁。实际修改写入审计，审计中保留设备号，省略显示名和备注。

前台 `GET /api/account/feedback-devices` 从当前数据库账号的反馈中按有效 `update_device_id` 分组，按最近接收时间倒序返回机器名、版本、反馈条数及最近反馈编号和时间，隐藏设备号。缺少标识的反馈只计入 `unidentified_count`，不按机器名或 IP 合并。匿名反馈不会关联到个人中心。

后台 `GET /api/admin/users/<id>/feedback-devices` 需要 `users:manage`、`updates:history:read` 和全量反馈读取权限。按目标账号执行相同分组，额外返回设备号，方便从账号详情跳转到设备。两个接口均支持 `limit`（1–100）与非负 `offset`。有账号管理权限时也可从反馈的提交账号打开账号详情。共享设备可出现在多个账号的记录中，反馈只证明一次提交，不建立所有权。

反馈全量查询可以用 `device_id` 筛选公开设备号，或用 `legacy_machine` 按完整机器名找缺少设备号的历史反馈。两种筛选口径独立。旧反馈跳往设备页时按完整历史机器名展示候选，同名的不同设备分别显示。设备号只用于排查关联，Web 账号归属和附件访问沿用各自的鉴权。直连与跳板使用不同更新源时，设备号也可能不同。

前台 `/feedback` 是个人只读页面，未登录先进入登录流程，配置管理员转到后台收件箱。后台 `/admin/feedback` 按原权限加载收件箱。自定义研发角色若保留反馈读取权限但没有后台入口，仍可通过账号菜单「反馈收件箱」访问 `/feedback?view=inbox`。收件箱仅在 API 返回 `can_manage=true` 时显示状态动作。个人页与收件箱均支持状态、北京时间日期范围、机器、版本和文本筛选，通过受控 fetch 下载附件，遇到 401、403、404 或传输失败会显示错误。

管理员可在列表直接标记已解决或重新打开，也可在详情开始处理、标记已解决和刷新。状态更新只合并当前反馈的状态及更新时间，保留详情权限和附件；迟到响应不能替换另一个反馈或重新打开已关闭的详情。更新后重新请求列表与统计。列表和详情读取超时会显示错误并允许重试，“处理中”计数使用静态时钟图标，不表示网络请求仍在加载。

批量操作支持勾选记录或“一键解决当前筛选”。后一操作用 `GET /api/feedback?view=selection&status=open` 按当前筛选一次读取同一目录快照，返回完整匹配数 `total` 和最多 500 个 `feedback_ids`，忽略列表页码。该视图要求管理范围。超过 500 条时先缩小筛选范围；用户确认后发送固定编号集合，之后的新反馈不包含在本次更新内。批量请求正文接受不重复的 `feedback_ids` 和 `status`；服务端逐条返回成功、未变化或失败，为实际变化写审计；失败项保留勾选供重试。

## 开发电脑读取反馈

统一入口为 PowerShell 7 的 `Scripts\download_feedback.ps1`。默认 `-Source Auto`：若本机有 `H:\ColorVision\Feedback` 挂载则直接只读定位附件，否则通过远程 API 下载。远程下载默认读取仓库 `Web/Backend/config.json` 中的 `upload_auth` 固定账号并发送 Basic 认证，不需要在每台电脑配置 API key。显式提供 `-BaseUrl` 或 `-Source Remote` 时走网络；`-Source Local -LocalRoot <路径>` 可指定另一挂载。不要重复下载已有共享附件，也不要修改共享目录里的原反馈文件。

用户明确要求“最新反馈”时使用 `-Latest`，按接收时间选择最新匹配记录，并报告所选机器名、北京时间与编号；不要求用户每次先手工找 ID。尚未写完或无法读取 `feedback.json` 的目录不参与自动选择，远程列表按需继续分页查找。需要指定机器时加 `-Machine`，浏览候选时用 `-List`。`-Latest` 找不到有效接收时间时明确失败，不把未知时间记录当作最新。原始文件时间受复制、同步影响，不参与排序。

```powershell
# 本机优先共享目录；没有挂载时自动从现有 HTTP API 下载到用户缓存目录
pwsh -NoProfile -File .\Scripts\download_feedback.ps1 -Latest -AllowInsecureHttp
pwsh -NoProfile -File .\Scripts\download_feedback.ps1 -Latest -Machine 'ARVR-STATION-07' -AllowInsecureHttp
pwsh -NoProfile -File .\Scripts\download_feedback.ps1 -List -AllowInsecureHttp
```

## 其他电脑下载

在新电脑拉取仓库并安装 PowerShell 7 后，直接运行下载脚本。固定账号跟随仓库中的 `Web/Backend/config.json` 分发，无需登录或配置环境变量。工具输出和报告不得显示凭据。此账号目前是服务端 `upload_auth` 管理账号，Basic 认证不区分使用它的电脑，也不提供反馈只读权限隔离。附件请求仍按账号、反馈编号、附件名、IP 和时间写入 SQLite 审计。服务端更改 `upload_auth` 后，维护电脑也需同步配置。已有的只读 API key 仍可显式指定 `-ApiKeyEnvironmentVariable COLORVISION_FEEDBACK_API_KEY` 使用，旧的 `Scripts/configure_feedback.ps1` 仅用于这条兼容路径。

```powershell
# 远程获取最新反馈；现有服务地址使用 HTTP，需要显式允许
pwsh -NoProfile -File .\Scripts\download_feedback.ps1 -Latest -Source Remote -AllowInsecureHttp

# 可选查询，只列出候选
.\Scripts\download_feedback.ps1 `
  -BaseUrl 'https://your-colorvision-host.example' `
  -List -Machine 'ARVR-STATION-07' -Query '黑屏'

# 也可按明确编号下载，并指定输出目录
.\Scripts\download_feedback.ps1 `
  -BaseUrl 'https://your-colorvision-host.example' `
  -FeedbackId '20260916_144318_BJT_ARVR-STATION-07_22ca2fafd648' `
  -OutputDirectory 'D:\ColorVisionFeedback'
```

地址优先使用显式 `-BaseUrl`，其次 `COLORVISION_FEEDBACK_BASE_URL`，最后才是当前服务默认地址。显式使用 API key 兼容路径时，脚本读取指定的进程环境变量；Windows 上也读取当前用户的已保存环境变量。默认下载缓存为用户 LocalApplicationData 下的 `ColorVision/Feedback/<反馈编号>`。它先取详情清单，再把每个附件流式写入同目录随机 `.part` 文件，核对字节数和服务端 SHA-256 后以原子 rename 落盘，最后写不可覆盖的 `feedback-manifest.json`。已存在且 hash 一致的附件会复用；内容不同则停止，不覆盖。失败临时文件会删除，未验证文件不会冒充完成。脚本只读反馈附件，不导入或覆盖 ColorVision / ARVRPro 正在运行的数据库。

HTTPS 始终优先。现有 HTTP 部署只能在用户明确选择 `-AllowInsecureHttp` 或保存 `COLORVISION_FEEDBACK_ALLOW_HTTP=1` 后使用；`-AllowInsecureLocalhost` 仍仅限模拟测试。HTTP 不加密固定账号密码、API key 或诊断附件；仓库内固定账号只阻止没有凭据的请求。脚本不跟随重定向，也不会绕过 TLS 证书校验。后续配置 HTTPS 时更新服务地址并取消 HTTP 选项。

动态公网 IP 加 DDNS 可以承载 HTTPS，证书绑定域名。但使用公开 CA 自动签发，需要公网 80 的 HTTP-01、公网 443 的 TLS-ALPN-01，或控制 DNS TXT 的 DNS-01 验证。外部只能开放 18080/18443 且没有 DNS 权限时，不能用这些高端口替代标准验证端口；自签名证书也不能让新电脑的浏览器自动信任。当前条件下保留 HTTP，不声称已经完成 HTTPS。

## 状态 sidecar 与下载完成边界

状态仅允许 `new`、`in_progress`、`resolved`，保存在 `.admin.json`。可从待处理直接标记已解决，无须先经过处理中。更新使用临时文件、fsync 和 `os.replace`；它不改 `feedback.json`，也不删除附件。相同状态不重复写。单条更新响应继续提供管理权限字段，但网页只合并状态字段，不把状态响应替换为新的详情。状态、附件与 SQLite 审计不是同一事务；批量也不是跨记录的整体事务，必须核对逐条结果。

管理控制台 `/admin` 按当前反馈读取或管理权限展示未解决、待处理和处理中数量，以及最早未解决反馈的接收时间；点击进入 `/admin/feedback?status=open|new|in_progress` 对应筛选。摘要加载失败显示不可用，不能当作零条待办。客户公共主页不展示这些管理数据。

反馈详情支持 `id` 查询参数，复制链接、直接访问或刷新后可重新打开同一稳定编号；未登录时登录返回地址保留编号和状态筛选。后台有全量读取权限且会话声明 `feedback_drawer_supported` 时，打开抽屉用 `GET /api/admin/feedback/<id>/drawer` 一次读取详情和内部处理记录。接口即时定位原目录，处理记录无效时详情仍可打开。之后两个区块可独立刷新，`GET /api/admin/feedback/<id>/handling` 要求 `feedback:read` 或 `feedback:manage`，`PUT` 要求 `feedback:manage` 并沿用浏览器 CSRF 检查。公共 `/feedback` 及其详情、列表和附件接口不交付内部记录。

处理记录 PUT 严格接受 `conclusion`（最多 4000 字符）、`fixed_version`（100 字符）、`verification`（4000 字符）及非负整数 `revision`；三个文本字段允许空值，状态仍可独立更新。操作人从已验证请求身份取得，客户端不能指定。记录保存在 `.admin.json.handling`，包含最新内容、操作人、UTC 修改时间、递增修订号和最近 20 次实际内容修改的快照；界面明确显示此历史上限。相同内容不新增历史或审计，状态切换和批量解决保留处理记录。写入与状态更新共用进程内锁并原子替换 sidecar；修订号不匹配返回 409，表单保留草稿供核对。当前锁不提供多进程并发写入保护。SQLite 审计仅记录反馈编号和修订号，不复制处理正文，也不与 sidecar 构成同一事务。

已有 `.admin.json` 无法解析时，状态更新与处理记录保存均拒绝覆盖；批量操作把该条记为失败，保留管理文件供排查，避免用空状态覆盖已有处理记录。

附件解析拒绝路径穿越、内部文件、符号链接、子目录和解析后越界。HTTP 路由在开始发送前写 `feedback_attachment_download` 审计，并使用 `<feedback_id>__<原附件名>` 作为浏览器下载名；Flask 对该 GET 路由的默认 HEAD 请求也会进入同一处审计，因此审计存在仍不证明客户端完整落盘。开发脚本的完成标准是本地 size 与 SHA-256 均匹配且临时文件已原子落盘。

## 验证范围

真实反向代理、TLS、超大现场 ZIP 与 ARVRPro 离线读取仍需部署前现场验证。
