---
knowledge_id: "delivery.backend-observability"
knowledge_type: "topic"
status: "current"
summary: "Backend HTTP访问、SPA体验与性能观测的统计口径、异步丢事件、每日HMAC关联边界、日界线和进程缓存；不等于真实人数或下载完成。"
aliases: ["访问统计", "性能观测", "Access Analytics", "Statistics", "AccessAnalyticsRecorder", "SqliteAccessTrafficQuery", "build_access_event", "build_web_experience_event", "daily_visitor_key", "uniqueVisitorDays", "errorDiagnostics", "reporting_utc_offset_minutes", "access_analytics_enabled", "record_slow_request", "build_performance_summary", "slow_requests", "stats/traffic", "perf/summary", "api/v1/analytics/events", "设备更新记录", "版本请求", "下载回执"]
code_paths: ["Web/Backend/services/access_analytics.py", "Web/Backend/services/performance_observability.py", "Web/Backend/app_setup.py", "Web/Backend/context.py", "Web/Backend/routes/public_api.py", "Web/Backend/routes/admin_api.py", "Web/Backend/config_loader.py", "Web/Backend/db/schema_version.py", "Web/Backend/db/repositories/jobs.py", "Web/Backend/services/scheduler.py", "Web/Frontend/src/pages/TrafficPage.tsx", "Web/Frontend/src/services/admin.ts", "Web/Backend/routes/update_requests.py", "Web/Backend/routes/update_history.py", "Web/Backend/services/update_history.py", "Web/Backend/db/repositories/update_history.py", "Web/Backend/db/repositories/update_requests.py", "Web/Backend/db/repositories/update_devices.py", "Web/Frontend/src/pages/DeviceUpdateHistoryPage.tsx", "Web/Frontend/src/pages/DeviceListPage.tsx", "Web/Frontend/src/pages/DeviceUpdateDetailPage.tsx"]
related: ["delivery.backend", "delivery.artifact-delivery", "delivery.backend-auth"]
---

# 访问统计、浏览器体验与性能观测

本页负责 Backend 观测数据的产生、聚合、读取与局限，不证明用户真实人数、网络传输完成或全站匿名化。统计入口需要的认证方式见[HTTP认证](./authentication.md)，部署和数据库位置见[Backend组成](./README.md)。

## 统计入口与口径

| 入口 | 数据含义 |
| --- | --- |
| `GET /api/admin/stats/overview` | 下载记录总数及当日数、索引计数、版本/缓存信息与当日HTTP访问摘要；不是扫描后核实的全部文件清单 |
| `GET /api/admin/stats/traffic?days=30&limit=10` | HTTP日/路由/客户端聚合、错误诊断、单列的SPA页面与Web Vitals，以及当前进程recorder状态 |
| `GET /api/admin/perf/summary` | 当前进程慢请求缓冲及最近任务运行中的慢/错误样本，不受traffic的days参数限制 |
| `POST /api/v1/analytics/events` | 公开接收浏览器页面或体验事件；202表示接受边界，不能当作持久化回执 |
| `GET /api/stats` | 旧插件下载统计，由 `download_stats.py` 读取，不是HTTP访问或SPA页面数 |

三个管理GET的端点要求均为 `stats:read`。`traffic` 的days默认30、范围1–365；limit默认10、范围1–100，非法值返回400。limit限制top路由、错误路由和top页面条数，不限制每天或客户端分类的行数。页面、HTTP请求和插件完成事件分开统计，不能相加成同一“访问量”。

## 设备更新记录

管理后台「设备管理」下，「客户端设备」汇总各设备的更新活动，同名同 IP 的设备号合并显示。「更新记录」逐条列出全站下载与查版明细。两个入口均要求 `updates:history:read`，默认授予管理员。可按 Windows 机器名或设备编号筛选主程序和插件，页面以北京时间显示。运维终端 ID、许可证激活密钥指纹和 Web 登录会话各有独立用途，不能用这些标识推断更新设备归属。

直接打开或刷新「更新记录」或设备详情的「更新历史」时，服务器确认查看权限后提示浏览器提前请求首批记录。查询沿用 Cookie 鉴权。

| 页面 | 时间和版本的来源 |
| --- | --- |
| 客户端设备 | `GET /api/admin/stats/update-devices?groupBy=machineIp` 汇总同名同 IP 的设备号，每台电脑只显示一行。点击版本号查看合并后的「版本与 IP」。|
| 版本与 IP | `GET /api/admin/stats/update-history?view=versions` 按完整设备号分页列出每次主程序查版和安装，包含时间、来源、版本、IP 和归属地。同版本的多次查版分别列出，组合安装只列主程序，重复回执按操作编号去重。缺失的版本或地址保留为空。|
| 更新历史 | `GET /api/admin/stats/update-history?view=timeline` 按完整设备号返回时间线。支持安装回执的客户端在同一次内置更新完成文件替换后，以同一个操作编号上报成功安装的组件及版本。较早的数据使用设备实际运行版本的变化，时间标为首次运行上报。发布说明按原版本与目标版本之间的已有条目展示。|
| 下载成功 | 客户端用 `POST /api/app/update-history` 回传本机下载校验完成的 UTC 时间、组件、下载前版本及所下载的版本。设备编号与其更新源绑定，同一事件重发只保留一条。管理员通过 `GET /api/admin/stats/update-history` 查询。|
| 版本请求 | `GET /api/admin/stats/update-requests` 展示服务端处理查版或包请求的时间、阶段、返回状态及已知版本。桌面查版会携带设备标识，下载器的分段请求和旧版请求通常只有本报告日的来源代号。同一出口可能对应多台机器。|

版本请求自部署后开始采集，沿用 HTTP 访问统计开关、异步写入及请求保留窗口。请求明细展示由来源地址和报告日派生的代号。带设备编号的主程序查版成功时，服务端保留来源 IP，设备更新历史显示每段运行版本首次上报的地址。安装记录显示服务器首次收到这次安装回执时看到的来源 IP。经过跳板或代理时显示服务端看到的连接地址，延后补传则对应补传时间。

设备列表和详情用 `includeUpdateSource=true` 查询整台设备的版本和来源，不受组件筛选影响。主程序版本只显示一个值。默认取最新请求携带的客户端版本（`lastReportedAppVersion`）。若随后收到主程序安装回执，或尚无运行上报，则显示最近一次回执的安装目标版本（`installedAppVersionAfterReport`）。版本可以回退。查版响应推荐的版本、下载回执和插件安装版本均不作为主程序版本。

「版本与 IP」按服务端接收时间（`recordedAt`）倒序。安装回执只在首次接收时记录时间和地址。旧回执缺少接收时间，版本汇总和明细用客户端安装完成时间代替，表中标明「安装完成时间」（`timeSource=completed`）。「更新历史」仍按安装完成时间和首次运行上报时间排列。

`latestUpdateSource` 取最近一次安装回执或未被回执覆盖的版本变化。仅有首次运行记录时标为「首次上报」，不能据此确认安装。该次 IP 缺失时，`fallbackCheckSource` 单独提供同一设备最近一次有 IP 的成功主程序查版记录，页面标为「最近查版」并显示查版时间和对应归属地。历史事件保留原地址和时间。没有可用地址显示「未记录」，只有下载回执时显示「暂无上报」。

写入带公网来源 IP 的运行上报或安装回执时，服务端用随 Web 包交付的 ip2region 离线库查询国家、省市和运营商，将可用结果与该条记录一起保存。相同地址可复用进程内缓存，打开时间线直接读取已保存的归属地。旧记录缺少归属地、内网地址或无法查询时仍可显示已有 IP。归属地反映 IP 的网络位置，地址经过代理或跳板时可能对应其出口。 [ip2region 上游](https://github.com/lionsoul2014/ip2region)

客户端实际提供的机器名、设备编号才写入设备字段。常规访问统计和 Web 服务器运行日志各有独立的数据范围。插件批量检查按 HTTP 请求记录一次，批次可能涵盖多个目标版本。

查询某台设备实际下载过哪些包，使用设备详情的「诊断记录 → 下载回执」或全站「下载成功」。静默预下载通过校验时记一次，从缓存安装不会再次记录下载。下载回执允许断网补传、跳版或同版重下。插件原版本未知时留空。

同一电脑直连和使用跳板时可能有不同设备号。`/admin/devices` 用 `groupBy=machineIp` 在筛选后、分页前按更新记录中的完整 Windows 机器名（忽略大小写）和列表显示的来源 IP 合并。缺少任一项时单列。显示名和反馈补充的名称不参与匹配。同名电脑共用出口时可能合并，来源地址变化后也可能重新分开。用任一设备号查询可定位合并行。省略 `groupBy` 时接口仍按原设备号查询。

合并行标记 `grouped=true`，按最近活动排序，请求和下载次数相加。只显示最近收到的运行上报或安装回执对应的版本和设备号，最近下载单独按下载时间选取。点击进入详情时，设备概况、更新历史、版本和请求查询都带 `groupBy=machineIp`，服务端按当前分组汇总并分页。各更新源独立计算版本变化，再按时间排列。仅有来源代号的请求仍在「版本请求」中查询。

有全量反馈读取权限并传入 `includeFeedback=true` 时，「全部组件」将历史反馈中的有效设备号与更新记录合并，按最近更新活动或反馈接收时间倒序、设备号升序分页。仅有反馈的行标记 `feedbackOnly=true`，接收时间已知时返回 `lastFeedbackAt`。反馈不生成版本请求、下载或安装回执。指定主程序或插件筛选时只统计该组件的更新活动。常规查询支持显示名，`machineMatch=exact` 仍按完整机器名匹配。反馈目录不可用时设备列表回退到更新记录。

点击机器名进入 `/admin/devices/<deviceId>`。有更新记录的设备默认打开「更新历史」，仅有反馈时打开「反馈」。旧客户端的主程序版本变化仅能追溯到后台留存的运行上报。只有首次上报时显示最早已知运行版本。完整安装器或手动离线安装可在以后上报主程序运行版本时体现，旧插件是否成功安装仍取决于有无安装回执。具备全量反馈读取权限的用户可查看[设备反馈](./feedback.md#关联设备更新记录)，总览显示精确关联数和按完整机器名匹配的历史候选数。旧的设备总览及详情链接会跳转到独立设备入口。

## HTTP事件在响应钩子产生，不等待文件发送

`app_setup.py::register_slow_request_logging` 在before-request记单调时钟，在after-request读取状态、耗时和已有 `Content-Length`，再构造 `AccessEvent`。耗时截至该响应钩子，不包含后续响应迭代、客户端下载或磁盘写入。体积只是声明的响应体长度：缺失/非法/负长度为0，HEAD、1xx、204、205、304也为0；不会读取或缓冲响应体来补算。有效长度的部分206响应按自身声明长度计入HTTP体积。

HTTP `visits` 是被记录的请求数，HEAD仍可增加请求数，只是体积为0。插件下载数的触发点则是专用路由的完整响应迭代，详见[制品交付](./artifact-delivery.md)；流中途断开可能已经有HTTP访问记录，却没有插件完成记录。

`should_record_access` 按Flask路由模板过滤：跳过OPTIONS、health/ready、旧 `/api/stats`，以及管理统计/性能、analytics、assets/media/brand/favicon等已列前缀。没有匹配规则的请求记作 `__unmatched__`，不是按原始URL逐条储存；不能把这些明确排除项扩大成所有探针、静态文件或未来路由都自动排除。HTTP机器人请求仍以 `bot` 客户端分类参与统计。

`SqliteAccessTrafficQuery` 从SQLite聚合表读取并补齐窗口内缺失日期为0，不会先flush队列。均值来自时长总和/请求数，错误为状态码>=400；新数据分4xx/5xx，旧合并错误保留为 `unclassifiedErrorResponses`。比例的单位为百分比而非0–1。`errorDiagnostics` 是日/模板/方法/状态码聚合，不含异常堆栈；`coverageRate` / `partial` 对比已有错误明细和总数，不能证明没有丢事件。读取也不保证与另一接口处于同一快照。

## SPA页面与Web Vitals是独立上报

`routes/public_api.py::api_web_experience_event` 只在已知请求 `Content-Length > 4096` 时先返回413，再解析JSON；这不是针对未知长度请求独立实施的4KiB流式读取上限。来源检查沿[CSRF规则](./authentication.md#浏览器csrf的准确条件)，该特定端点通过来源检查后免Session token，并不要求登录，也不证明上报内容来自可信真人。

正常入库的请求体只允许以下字段，不接受客户端时间、完整URL、query、referrer、metric ID或DOM目标：

| kind | 精确字段与值 |
| --- | --- |
| `page_view` | `kind`、`route`、`navigationType`；后者只接受hard/spa |
| `web_vital` | `kind`、`route`、`metric`、`value`；metric为LCP/CLS/INP，不区分大小写 |

route最多256字符，拒绝query、fragment、反斜杠和双斜杠；仅支持 `normalize_web_route` 的固定页面和模板，如 `/plugins/:pluginId`、`/browse/*`、`/transfer/share/:token`，未知页面返回400。日和时间取服务端接收时间；识别为bot时在路由校验后直接返回202、`recorded=false`，不入队。

LCP/INP取值0–120000，单位ms；CLS为0–10，单位score。值被舍入后按当前代码阈值分桶：LCP的good上界2500、needs_improvement上界4000；INP为200/500；CLS为0.1/0.25。查询返回样本数、平均、最大值和质量计数/比例，**没有p75或按metric ID去重**。重复合法上报会重复累计，浏览器未发送、被拦截或队列丢失都可能使样本不完整。

HTTP聚合使用 `access_*` 表；SPA页面/路由去重使用 `web_page_daily`、`web_page_visitor_daily`；体验指标使用 `web_vital_daily`。`web.summary` 不混进HTTP `summary.visits`，也不能用API请求数代替页面导航次数。

## 每日HMAC是有限去标识，不是不可关联承诺

HTTP事件以路由模板和desktop/mobile/tablet/bot/other分类替代具体URL与完整User-Agent，事件/聚合表不保存原始地址、query或referrer。`daily_visitor_key` 使用配置secret、报告日和 `remote_addr` 做HMAC，取24个十六进制字符；无地址时不产生visitor key，但请求/页面计数仍可增加。

- HTTP当天 `uniqueVisitors` 按该key去重，不是自然人或设备去重。共享出口可能合并，地址变化可能拆分；客户端分类的unique计数归入该key当日首次出现的类别，不能当成独立设备人数。
- 跨日 `summary.uniqueVisitorDays` 与 `clients[].uniqueVisitorDays` 是每日去重数之和，不是跨日去重人数。SPA的web日总数跨页面去重，top页面按各自路由/日计数，其unique数相加也不等于全站人数。
- 每日key值会变，但HTTP与SPA同日使用相同key；数据库保留其day、首次/末次时间、访问次数，SPA去重表还带路由。持有同一secret和候选地址可重算，不能写成“任何人都无法跨日关联”或“库中只有无关联总数”。Web Vital行本身不带visitor key。

这只是本统计事件边界，不覆盖账号会话、管理审计、Web服务器/代理日志。尤其慢请求与recorder错误见下文，不能套用聚合表不含具体路径的保证。

## 异步队列、202与失败

`AccessAnalyticsRecorder.submit` 将已清洗事件和提交时的数据库路径一起入队。后台线程按路径分组，每组用 SQLite 事务写入。默认每批最多 128 条，取到首条后立即收集当前可用条目，不等待凑满。0.5 秒是空队列等待间隔。数据库锁等待发生在后台线程。HTTP 入口在生产和测试中都异步提交。

- HTTP after-request忽略submit的false结果；构造/提交异常被捕获，不以统计失败改写原业务响应。入队仍有计算、锁与线程启动开销，不能承诺零延迟。
- SPA POST若submit返回false则返回503；成功入队返回202、`recorded=true`。后台稍后失败仍会丢弃这批事件，不重试、不持久保存队列，也无响应回补。
- `pending` 包含已取出但尚未完成的批次，未必小于队列capacity；`dropped` 是进程内已知丢弃累计值。`lastError` 截断到500字符，下次成功写入会清空；`lastFlushAt` 是最近成功写入时间，不是最后一次入队时间。错误文本不另做路径脱敏。
- `flush()` 只等待pending归零，失败批次同样会减pending，返回true不证明零丢失。退出时 `close()` 默认只等待worker最多2秒，不能保证崩溃、强制退出或超时后队列全部落库；重启也重置这些健康计数。

`access_analytics_enabled=false` 当前只关闭HTTP after-request的聚合分支，**SPA POST没有检查此开关**；慢请求采样也不受它控制。不能把它描述为全站遥测/性能观测总开关。

## 报告日、历史迁移和保留窗口

`reporting_utc_offset_minutes` 默认480（UTC+08:00），接受整数分钟-720至840；这是固定偏移，不是有夏令时规则的地理时区。事件时间仍存UTC，day和每日HMAC按该偏移划分；`downloadsToday` 也用该报告日转换得到的UTC半开区间读取 `download_log`。

启动组成时调用 `configure_access_analytics_calendar` 记录偏移及生效时间。有既有HTTP日聚合时标记 `legacyCalendarDataThroughDay`，不重分配旧日数据。返回的 `calendarBoundaryEffectiveAt`、`legacyCalendarDataThroughDay`、`hasLegacyCalendarData` 是解释历史日界线的线索，不是旧统计已迁成同一时区的证明；当前旧数据标记以 `access_daily` 是否有行决定，不代表逐一核实SPA表历史。仅热改进程配置不会自动重跑启动时的日历迁移。

schema v6移除历史HEAD声明体积，v7给后续请求增加4xx/5xx字段且不猜旧错误类别，v8建立日历metadata表；日历值由应用配置步骤写入。原始请求未保存，不能从这些日聚合精确重建旧时区分布。

访问保留默认90个报告日，清理函数允许1–3650，删除 `day < 今天-(保留天数-1)` 的HTTP/SPA/访客/Vital行。它由计划清理触发，不是读取时即时TTL；超期行也可能在清理执行前存在。计划触发见[后台任务](./jobs.md)，已识别快照的清理和失败结果见[备份与保留](./backup-retention.md)；这些写/删除操作不因本页说明而获得执行授权。

## 性能缓冲和页面上的旧结果

`context.py` 默认慢请求阈值500ms。`record_slow_request` 保存最近100条进程内样本，包含UTC时间、method、path、status和duration；进程重启清空，不是跨worker共享或持久化的全量性能历史。

`RequestDiagnostics` 另外按普通页面/API请求和文件传输分别保存最近100条慢事件，各返回最后20条，避免大量传输挤掉应用诊断。文件下载、附件、上传内容归入传输；传输列表、会话查询和删除仍是应用请求。每秒聚合所有请求的次数、4xx/5xx、耗时总和与固定直方图，保留最近300秒。平均耗时与P95来自窗口内全部请求；`p95_upper_ms` 是分桶上界估计，最高桶超过15000ms时用 `p95_overflow` 标记。慢事件按容量保留，可能早于五分钟窗口，应查看各条时间。`observed_seconds` 表示当前进程最多已观察多久，进程重启清空，各worker不合并。耗时截至生成响应，不包含完整流式下载时间，不能当作传输速度或客户端完成时间。

实际传入的是 `request.path`，**不是Flask路由模板**；缓冲仅截断path到2048字符，控制台慢日志也打印具体路径。路径中可能带文件名、ID或分享token，不能称为已去除所有业务标识；访问聚合的排除规则不用于慢请求分支，统计/探针自身过慢也可进入缓冲。

`build_performance_summary` 返回缓冲最后20条，保留其时间顺序；任务则先由 `SqliteJobRepository.recent_runs(20)` 按ID倒序读取最近20条，再筛duration>=1000ms或status=error。不是从所有历史中寻找20条最慢/失败任务；较旧错误可能不在结果中，低耗时interrupted也不会只因中断而入选。任务行沿用job_runs的summary/error等字段，不是重新脱敏的HTTP聚合。

性能 GET 每次组合进程内缓冲与任务查询。`TrafficPage.tsx` 进入页面时并行读取流量统计和近期性能。两个面板各自刷新与重试。切换统计周期只请求流量统计，并在新结果返回前清除旧周期数据。刷新同一周期失败时保留此前的成功结果及其时间。近期性能的采样时刻参见 `generated_at` 和 `process_started_at`。

概览请求 `GET /api/admin/stats/traffic?view=health`，只查询当前报告日的一行聚合并附带recorder状态和近期计数，不读取路由、客户端或体验排名。权限仍要求 `stats:read`。健康提示优先报告recorder当前错误，其次按本进程最近五分钟的5xx/4xx判断；没有请求样本时显示未知。今日累计错误另行展示，不用历史错误宣称故障仍在持续。概览各模块独立加载，15秒超时；刷新保留上次成功值，失败显示该值的时间并可单独重试。账户或权限改变时丢弃旧值。后台内部按钮使用SPA导航，浏览器原生的新标签打开方式仍可用。

## 配置与验证范围

| 配置项 | 默认值与当前边界 |
| --- | --- |
| `access_analytics_enabled` | true；只控制HTTP聚合分支 |
| `access_analytics_queue_size` | 4096；构造器至少1，仅限制等待队列 |
| `access_analytics_batch_size` | 128；构造器至少1 |
| `access_analytics_flush_interval_seconds` | 0.5；构造器至少0.05秒，不是持久化SLA |
| `access_analytics_retention_days` | 90；清理函数1–3650 |
| `reporting_utc_offset_minutes` | 480；-720至840整数分钟 |

队列参数在应用组成时读取，修改配置不自动重建recorder；`app_setup.py` 对队列大小/批量/等待间隔使用 `value or default`，数值0会回到默认值，再经构造器下限处理。慢请求阈值和100条容量是当前代码/context值，不应据此发明同名JSON配置开关。


HTTP 入口用例在查询统计前通过 `flush()` 等待队列处理完成，再核对持久化结果。队列写失败、进程退出、无长度 4 KiB 请求、统计关闭时 SPA 仍入库、多 worker 合并和代理地址真实性需要单独验证。每日 key 变化不保证无法关联。排查缺数先看口径、日界线、pending/dropped 与页面旧结果，不应只按 HTTP 200 或 202 断言数据完整。
