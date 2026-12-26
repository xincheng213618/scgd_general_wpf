---
knowledge_id: "delivery.backend-accounts"
knowledge_type: "topic"
status: "current"
summary: "Web 注册、权限、可选两步验证、改密与找回、登录会话及撤销。配置管理员和数据库账号的凭据与撤销机制不同。"
aliases: ["两步验证", "2FA", "TOTP", "动态验证码", "恢复码", "Web账号", "公开注册", "public_registration_enabled", "auth_version", "must_change_password", "配置管理员", "强制改密", "密码找回", "user_sessions", "角色权限", "replace_role_permissions", "force_logout", "password_changed_at", "用户账号", "登录会话", "保持登录", "登录有效期", "登录跳转", "个人中心"]
code_paths: ["Web/Backend/routes/public_pages.py", "Web/Backend/routes/admin_api.py", "Web/Backend/services/auth_service.py", "Web/Backend/services/two_factor_service.py", "Web/Backend/services/session_service.py", "Web/Backend/services/browser_session.py", "Web/Backend/services/permission_service.py", "Web/Backend/services/account_settings.py", "Web/Backend/services/config_persistence.py", "Web/Backend/services/login_throttle_service.py", "Web/Backend/services/registration_rate_limit_service.py", "Web/Backend/services/password_recovery_service.py", "Web/Backend/services/account_activity_service.py", "Web/Backend/services/account_security_cleanup.py", "Web/Backend/config_loader.py", "Web/Backend/db/schema_version.py", "Web/Backend/db_cache.py", "Web/Frontend/src/hooks/useAuthSession.ts", "Web/Frontend/src/layouts/PublicLayout.tsx", "Web/Frontend/src/pages/LoginPage.tsx", "Web/Frontend/src/utils/registrationPolicy.ts", "Web/Frontend/src/layouts/AccountLayout.tsx", "Web/Frontend/src/pages/AccountPage.tsx", "Web/Frontend/src/utils/accountNavigation.ts", "Web/Frontend/src/components/AccountSessionsCard.tsx", "Web/Frontend/src/components/AccountPasswordCard.tsx", "Web/Frontend/src/components/AccountTwoFactorCard.tsx", "Web/Frontend/src/pages/UsersPage.tsx", "Web/Frontend/src/components/UserDetailsDrawer.tsx", "Web/Frontend/src/services/auth.ts"]
related: ["delivery.backend", "delivery.backend-auth", "delivery.backend-feedback"]
---

# Web账号、角色与会话生命周期

`routes/public_pages.py` 负责浏览器登录、注册和个人账号，`routes/admin_api.py` 负责账号管理；`auth_service.py`、`session_service.py` 和 `permission_service.py` 分别持有账号、登录会话与角色权限。这里的 Web 账号不是 WPF 本地 RBAC，也不代表外部 Codex 账号。HTTP凭据选择、API key和CSRF见[认证边界](./authentication.md)。

本页的启停、重置、撤销、删除和策略修改会改变数据库或配置，不是只读诊断，也不构成执行授权。数据库/配置路径及启动前提见[Backend组成](./README.md)。

## 账号角色与真实默认值

| 身份或配置 | 当前契约 |
| --- | --- |
| 配置管理员 | 来自 `upload_auth`；登录时不创建数据库用户，也不给Session设置 `user_id` / `auth_version` / `login_session_id` |
| 数据库账号 | 支持 `admin`、`developer`、`user` 三种角色，来源为 `self_registered`、`administrator_created` 或迁移的 `legacy` |
| 默认注册策略 | `config_loader.DEFAULT_CONFIG` 与示例配置的 `public_registration_enabled` 均为 `true`；正常加载合并后的默认配置允许公开注册 |
| fail-closed检查 | `account_settings.is_public_registration_enabled` 收到缺失字段或非JSON布尔值时返回false；这不等于正常应用默认关闭注册 |
| 初始角色授权 | `admin` 固定全部权限；`developer` 默认仅有 `admin:access` 与 `feedback:read`；`user` 保留既有角色权限，但反馈始终按本人 owner 范围读取且不保留旧的 `feedback:read` / `feedback:manage` grant |

配置管理员用户名忽略大小写地保留，公开注册和后台创建不能占用它。旧数据库若有同名shadow记录，管理响应标记 `is_config_admin`，不能通过用户管理编辑、启停、改角色、重置密码、强制改密、强制下线或删除；新的浏览器登录以当前配置凭据为准，不退回shadow密码。

配置管理员没有数据库 Session 记录，不能在个人中心修改资料、密码或列出独立会话。首次开启两步验证前，修改 `upload_auth` 不保证撤销已签发的 Cookie。首次开启后，服务检查独立的绑定版本和配置凭据标识，轮换凭据或更改两步验证使旧 Cookie 失效。绑定属于唯一配置管理员身份，改名不解除绑定。

## 注册与账号字段

| 接口 | 行为 |
| --- | --- |
| `GET /api/auth/session` | 返回登录状态、角色、有效权限、`can_access_admin`、强制改密标记、注册能力提示与CSRF token；提示不代替写接口重新检查策略 |
| `POST /api/auth/register` | 只创建 `user`，成功后建立当前登录Session，返回 `201`；策略关闭为 `403` |
| `GET /api/admin/settings/accounts` | 读取实际注册策略，要求 `settings:manage` |
| `PUT /api/admin/settings/accounts` | 请求体必须且只能含布尔 `public_registration_enabled`；持久化配置后更新进程内配置，不影响既有账号或后台创建账号 |
| `POST /api/admin/users` | 创建 `admin`、`developer` 或 `user`，来源为 `administrator_created`，设置 `must_change_password=true`，要求 `users:manage` |

账号名为3–32个ASCII字母、数字、下划线、点或连字符，用户名重复忽略大小写。新数据库密码按Python字符串长度要求15–128个Unicode字符，允许空格和口令短语，不要求字符种类组合。该校验覆盖注册、后台创建/重置和自助改密；已有短密码hash和配置管理员凭据不会因此被迁移或自动拒绝。自助改密还检查当前密码，并拒绝新旧密码完全相同。

资料编辑只改 `display_name` 和 `email`：前者trim后最多64字符；后者trim并转小写，非空时检查格式，最多254字符。`password_changed_at` 表示秘密实际替换时间：新注册初始化，重置/自助改密更新，仅设置强制改密标记不更新。schema v26为旧记录从创建时间回填，不是证明当时发生过一次改密。

注册按 `request.remote_addr` 计数：每源10分钟最多20次尝试、每小时最多5次成功；进行中的预约也占成功窗口容量。计数和预约在SQLite中，重启不清空。超限为 `429` 并带 `Retry-After`，预约服务失败为 `503`；后台创建不占公开注册配额。来源地址是服务实际看到的远端地址，不能仅凭此保证代理后每个终端各有独立额度。

注册设置使用 `config_persistence.persist_config_values`：在进程内锁中合并已有JSON，以临时文件、flush/fsync及 `os.replace` 替换文件，再更新live mapping；不会允许该接口改 `upload_auth` 等其它字段。这是配置文件替换边界，不是配置、账号数据库和审计的统一事务。

## 角色授权与权限修改

`GET /api/admin/permissions` 和 `PUT /api/admin/roles/<role>/permissions` 要求 `permissions:manage`。应用装配时初始化目录，GET 用一个只读事务取权限、成员计数、授予项和 revision。PUT 在自己的事务内生成保存后的矩阵再提交。配置管理员不计入数据库成员。`admin` 权限固定，`user` 与 `developer` 可替换权限集合。选择 `feedback:manage` 会同时加入 `feedback:read`。

PUT必须给字符串数组 `permissions`，可给由64个小写十六进制字符组成的SHA-256格式 `expected_revision`。传入旧revision会在事务内返回 `409 permission_revision_conflict`；不传则没有这一乐观并发前置条件。非法权限为 `400`，修改admin为 `409`，未知角色为 `404`。成功响应含增加/移除权限、受影响活跃账号数和新revision，并写审计。

普通Session每次授权读取live角色矩阵，因此移除权限后不必重新登录就会被对应接口拒绝；`can_access_admin` 只表示后台入口能力，不保证每个操作都获准。更改某人的角色与更改角色权限是不同操作：前者撤销该人的会话，后者影响该角色的所有账号而不要求全体下线。新权限默认授予哪些角色由权限目录定义；反馈权限采用最小授权，不能再假设新权限总会同时授予 admin/user。

角色permission和API key可申请scope不是同一目录，`admin:*` 也不是user角色中必须持有的普通权限。端点的真实要求及凭据差异见[认证与scope](./authentication.md#端点permission不等于api-key可申请scope)。

## 查询、个人资料和活动

| 接口 | 返回或限制 |
| --- | --- |
| `GET /api/admin/users` | 无查询参数时保留原数组；有查询参数时返回分页对象。支持 `q`、`role`、`origin`、`status`、`password_state`、`recovery_state`、`sort_by` / `sort_order`、`limit` / `offset` |
| `GET /api/admin/users/<id>/details` | 账号、待处理恢复申请、角色权限、有效Session和分页活动；`activity_limit` 默认8、范围1–50，offset非负 |
| `GET /api/admin/users/<id>/details?view=activity` | 账号详情内翻页时仅取顶层 `activity`，沿用上面的账号范围、权限和分页参数 |
| `PUT /api/admin/users/<id>/profile` | 后台更新显示名/邮箱；不等于改用户名、角色或密码 |
| `GET/PUT /api/account` | 当前Session自己的资料及权限；数据库账号可编辑资料，配置管理员不可编辑 |
| `GET /api/account/sessions` | 当前数据库账号的未撤销Session、IP、User-Agent、时间与 `is_current`；不提供其它账号的列表 |
| `GET /api/account/activity` | 当前账号的隐私限定活动时间线；limit默认8、范围1–50，offset范围0–100000 |

用户分页查询的 `q` 最多100字符；role为admin/developer/user，status为active/inactive，origin为三种账号来源，password_state为pending/ready，recovery_state为pending/none。排序只允许username、display_name、email、role、account_origin、is_active、active_session_count、created_at、last_login_at、password_recovery_requested_at；方向asc/desc，默认desc，limit默认20且1–100，offset非负。不是接受任意SQL排序表达式。

账号列表和待处理恢复读取先检查到期申请，有到期记录时才用写事务结案。用户分页的条目、总数和全局摘要来自同一次 SQLite 只读事务。Session 列表先以只读连接取得会话，发现未撤销的旧 `auth_version` 记录时才用事务重查并撤销。当前会话的前置校验仍可能更新活动信息。“活跃 Session 数”统计未撤销且版本匹配的记录。

## 自愿开启两步验证

个人中心 `/account?tab=security` 支持普通用户、数据库管理员和配置管理员。新老账号默认关闭，注册和未绑定登录保留原流程。首次设置需再次确认当前密码，用验证器应用扫码或手动添加密钥，5 分钟内验证首个动态码才生效。验证码为 6 位 TOTP，每 30 秒变化，接受前后各一个时间步，已使用或更早时间步不能再次登录。绑定后立即登录请等下一组码。

已绑定账号仍先验证密码。`POST /api/auth/login` 与 `POST /login` 的 JSON 请求返回 202、`authenticated=false`、`two_factor_required=true` 和临时 CSRF 令牌，兼容表单跳转到第二步。等待期间无登录权限，刷新页面可从会话状态恢复。5 分钟内向 `POST /api/auth/2fa/verify` 提交动态码或一次性恢复码，成功才写登录时间、发放会话、应用原返回地址和保持登录选项。取消用 `POST /api/auth/2fa/cancel`。同一账号 5 分钟内失败 5 次会暂停 5 分钟，重新提交密码不会重置这个限制。

`GET /api/account/2fa` 只返回开启状态和剩余恢复码数量。该路径的 POST 子路径为 `setup`、`confirm`、`cancel`、`recovery`、`disable`。8 组恢复码只在生成时显示，须单独安全保存。重新生成或关闭需当前密码与有效动态码或恢复码，会撤销其他会话并作废原恢复码。换手机前先关闭再重新绑定。密码重置不会解除两步验证。手机和所有恢复码同时丢失时没有网页自助解除入口。

数据库 v32 新增绑定、恢复码摘要和临时请求表。首次开始绑定会在账号数据库同目录创建 `two-factor.key`，用于加密验证器密钥。限制目录权限并将密钥单独备份，禁止放入文件服务目录。恢复数据库需配套原密钥，密钥缺失时动态码验证返回 503，仍可使用未消费的恢复码。不要把已绑定的数据库交给不识别两步验证的旧服务。绑定、验证、恢复和后续会话均应通过 HTTPS 或受保护的加密通道。发布脚本继续按原有 Basic 和 Bearer 策略认证，复用配置密码的 Basic 入口不受网页两步验证保护。

## 密码与Session状态转换

网页登录默认使用会话 Cookie，关闭浏览器后是否恢复取决于浏览器。Flask 默认校验签发时间不超过 31 天，清除 Cookie、退出登录或撤销会话都可提前结束登录。旧 Cookie 保留原行为。

在个人设备勾选「保持登录 30 天」后，`POST /api/auth/login` 或 `POST /login` 的 JSON 请求用布尔值 `remember: true` 表示同意。兼容表单接受 `on`、`1` 或 `true`。登录成功后，浏览器和服务端按同一个签名截止时间到期，访问页面或更新 Cookie 不延长这 30 天。注册不自动勾选。HTTP 明文连接可能泄露密码和登录 Cookie，管理端应全程使用 HTTPS。

从网站直接登录，有后台权限时进入 `/admin`，其余账号进入 `/account`。有明确、安全且获准的站内 `next` 时优先返回原地址，强制改密始终优先。配置管理员的密码由服务器配置管理，个人中心不提供改密入口。

数据库登录在cookie中保存 `user_id`、`auth_version` 和随机 `login_session_id`，同时在 `user_sessions` 建记录。前置校验只在 `_session_account_requires_validation` 列出的 `/admin`、`/account`、`/transfer`、`/browse`、`/upload` 页面及 `/api/` 等路径前缀上刷新，不是全站每个请求统一检查。它检查账号存在且启用、cookie与账号版本一致、对应Session记录未撤销且版本匹配；不满足时清cookie。检查的是后续请求，不主动中断已经执行中的请求。

兼容旧cookie时：缺 `auth_version` 只有账号版本仍为0才可升级；缺 `login_session_id` 的已签名且版本合法cookie会补建记录。普通强制下线操作撤销现存Session记录但不提升账号版本，不能宣称它等同于轮换账号全部认证材料，或撤销所有尚未升级的历史cookie。

| 操作 | 密码/标记 | Session结果 |
| --- | --- | --- |
| `PUT /api/admin/users/<id>/role` | 改角色时提升auth_version | 撤销目标现有Session；不能改当前Session账号角色，不能降级最后一个活跃数据库admin |
| `POST .../<id>/disable` / `enable` | 状态实际改变时提升auth_version，不换密码 | 路由撤销旧Session并清登录失败来源；禁用还结案恢复申请。启用不复活旧会话 |
| `POST .../<id>/password` | 重置hash、提升版本并更新password_changed_at；为别人重置设置强制改密 | 撤销旧会话；只有以目标本人的当前Session认证进行自重置时才恢复/补建当前会话，并不设置临时密码标记 |
| `POST .../<id>/password-change-required` | 不替换hash，只设标记并提升版本 | 撤销会话、清登录失败来源；用户再用原密码登录后仍须自行更换秘密 |
| `POST .../<id>/sessions/revoke` | 不改密码、角色或auth_version | 撤销现存Session记录；用户可用原密码重新登录 |
| `PUT /api/account/password` | 验旧密码，写新hash、提升版本、清强制改密标记 | 撤销旧会话，恢复/补建当前会话；其它浏览器后续请求失效 |
| `DELETE /api/account/sessions/<id>` | 不改账号版本 | 仅撤销属于自己的其它Session；当前会话返回409，不存在/不属于自己返回404 |
| `DELETE /api/account/sessions/others` | 不改账号版本 | 撤销除当前以外的记录，不停用账号 |

表中 `.../<id>` 均指 `/api/admin/users/<id>`。当前Session账号不能从后台被禁用、改角色、强制下线、强制改密或删除。最后一个活跃数据库admin的禁用/降级检查与账号更新在 `BEGIN IMMEDIATE` 内完成；配置管理员不计入这条数据库人数检查。

强制改密登录仍返回 `authenticated=true`，但权限列表为空、`can_access_admin=false`。前置门禁允许个人页面、Session状态、个人资料GET、Session/活动GET、退出及密码PUT；资料PUT和撤销其它Session不在这份放行列表。它约束已列出的管理/账号/Transfer路径及共用认证，不是封锁整个公开站点；其它协议是否接受独立Basic/Bearer仍看自己的前置门禁，不能只凭AuthPolicy单元测试推断所有HTTP入口会绕过标记。

浏览器合并进行中的会话检查。查询登录状态遇到 502 时自动重试一次。首次查询仍失败或响应缺少有效登录标记时，依赖会话的页面保留地址并提供重试。已有会话时，查询失败保留此前状态。登录、注册或退出返回的会话会取消此前的检查。强制改密成功后读取服务端会话以恢复当前权限，即使此时用户已切换页签。个人资料、登录会话和活动各自加载与重试。个人中心的 GET 复用本次请求已验证的账号，权限和后台入口状态取自同一次授权查询。

前台个人中心 `/account` 默认显示个人资料，`tab=sessions` 管理登录会话，`tab=devices` 查看[反馈设备](./feedback.md#关联设备更新记录)。同一台电脑可以产生多个登录会话，退出登录不影响客户端激活或更新记录。配置管理员可查看资料、两步验证、活动和权限。强制改密时默认打开密码表单，仍可查看会话和活动。

后台「用户与权限 → 用户账号」按数据库账号管理。列表的会话数可打开登录会话页签。`/admin/users?userId=<id>` 可按稳定 ID 直达详情，已删除的账号不会按同名新用户重定向。具有相应权限时，详情单列反馈设备，提交人和设备的关联仅用于排查反馈。

Session活动最多按5分钟间隔更新，IP或User-Agent改变时也会更新；这些字段是记录信息，不用于把会话锁死在某个IP/浏览器。30天未活动记录由 `cleanup_account_security_data` 清理时撤销，旧撤销记录也有30天历史保留；不是每次 `validate_user_session` 都按闲置时间独立判过期，也不保证到点立即执行清理。

## 管理员辅助找回与限流

`POST /api/auth/password-recovery` 接受用户名或邮箱 `identifier`，trim后非空且最多254字符。它不发邮件、不直接重置密码；已接受的有效请求对匹配、不存在、停用和配置账号给相同 `202` 文案，不能据响应判断账号是否存在。缺失/过长输入为400，来源限流为429并带 `Retry-After`，服务失败可为503，浏览器请求还可能先被CSRF拒绝；不是所有请求无条件202。

每源15分钟最多10次找回尝试，SQLite计数跨重启保留。匹配启用的数据库账号才合并为一条pending请求；同账号1分钟内重复提交不重复计数，之后更新last_requested_at和request_count（最高999）。距最近一次实际记录7天的请求转为系统结案 `expired`，退出pending筛选/总数，可再提新申请；过期记录是历史，不立即全部删除。

后台重置密码后尝试以 `administrator_password_reset` 结案，自助改密尝试以 `self_password_change` 结案；禁用以 `account_disabled` 结案。仅要求下次改密不会假装已经替换密码。后台可读登录/注册安全状态并清理：

| 接口 | 含义 |
| --- | --- |
| `GET /api/admin/login-security` / `POST .../unlock` | 查看登录失败窗口，按username清来源计数；登录失败按规范化用户名跨来源聚合，15分钟5次失败触发15分钟锁定 |
| `GET /api/admin/registration-security` | 显示blocked/tracking、尝试/成功窗口、在途预约及到期信息；q最多64字符，limit默认20且1–100，offset非负 |
| `POST /api/admin/registration-security/clear` | 按非空且最多64字符的ip_address清已完成计数；保留在途预约，完成后仍记入额度，不是把并发请求抹掉 |

这些入口要求 `users:manage`。两个 GET 使用只读快照。登录安全的名单、计数和来源取自同一事务。注册安全按读取时刻排除过期窗口，历史数据由注册流程和保留任务清理。登录和注册页签独立刷新，浏览器和页签均可见时，当前页首个窗口到期后会重新读取一次。同条件刷新失败时保留旧结果并提供重试。手工清理写审计。启停账号、后台重置密码和单个或批量强制改密也会清登录失败来源。

## 删除、批量与部分成功

`DELETE /api/admin/users/<id>` 要求先禁用数据库账号，再在JSON中确认当前 `username`（忽略大小写比较）；未禁用为409，缺少/不匹配确认值为400，不存在为404。删除包含账号/hash、Session历史、密码恢复记录及匹配登录失败来源，不进回收站；既有管理审计不是随账号级联删除，但仍受独立审计保留策略约束。

`POST /api/admin/users/bulk-security` 只接受 `action=force_logout` 或 `require_password_change`，`user_ids` 必须是1–100个正整数（bool不算整数），校验长度后去重。不存在、配置管理员、当前Session账号分别返回逐项失败；正常返回的HTTP200仍需检查 `succeeded`、`failed` 和 `results`，不是全体成功。每项独立推进，已成功项不会因后续项失败回滚。

单项安全操作也没有跨服务整体事务：密码/hash/version先由auth_service提交，再由session_service撤销/恢复记录、处理限流/恢复申请并写审计。后台重置和自助改密的恢复申请结案异常会被捕获并记录，不撤销已成功改密；其它后续异常也可能在部分提交后返回错误。批量某项标记 `operation_failed` 不证明该项未改变密码标记或Session。应重新读账号/会话状态核对，不能把“响应失败”当作可以无条件重试的未执行证明。

## 验证范围与缺口

部署验收需核对数据库迁移、登录和找回限流、会话撤销及权限收缩后的实际效果。

部署验收需分别验证数据库账号和配置管理员的首次绑定、原 Cookie 撤销、凭据轮换、跨进程并发验证、恢复码单次使用和备份恢复。未开启账号与自动发布凭据需独立回归。
