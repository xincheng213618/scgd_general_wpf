---
knowledge_id: "delivery.backend-public-data"
knowledge_type: "topic"
status: "current"
summary: "公共站点首页、发行、更新、日志、工具和 Android 清单查询已提交的 SQLite 索引。文件浏览按需读取制品目录。"
aliases: ["公共站点读模型", "首页汇总", "发行归档分页", "changelog分页", "Android更新清单", "文件浏览", "api/site/home", "api/site/releases", "api/site/changelog", "api/site/browse", "get_compact_releases_from_index", "get_compact_home_releases_from_index", "build_index_page_context", "build_changelog_page", "split_changelog_sections", "build_indexed_android_update_manifest", "select_latest_android_release", "is_public_storage_path", "available_count"]
code_paths: ["Web/Backend/routes/pages.py", "Web/Backend/marketplace_services.py", "Web/Backend/page_contexts.py", "Web/Backend/services/artifact_index.py", "Web/Backend/services/home_overview.py", "Web/Backend/services/release_catalog.py", "Web/Backend/services/update_catalog.py", "Web/Backend/services/storage_events.py", "Web/Backend/services/setup_download.py", "Web/Backend/app_releases.py", "Web/Backend/app_changelog.py", "Web/Backend/services/changelog_catalog.py", "Web/Backend/services/changelog_publication.py", "Web/Backend/storage_browser.py", "Web/Backend/services/public_storage.py", "Web/Backend/services/android_update.py", "Web/Backend/services/app_latest_version_cache.py", "Web/Backend/services/app_publication.py", "Web/Backend/update_retention.py", "Web/Backend/services/spectrum_release.py", "Web/Backend/services/docs_site.py"]
related: ["delivery.backend", "delivery.plugin-catalog", "delivery.artifact-delivery", "delivery.file-transfer", "delivery.backend-auth"]
---

# 公共站点数据、分页与文件可见性

`routes/pages.py` 提供 JSON 和下载入口，`MarketplaceDataService` 查询目录，`page_contexts.py` 组织展示数据。插件、文件交付、中转和服务包各有独立接口。 [插件目录](./plugin-catalog.md) [HTTP 文件响应](./artifact-delivery.md) [文件中转](./file-transfer.md) [CVWindowsService 服务包](./cvwindowsservice.md)

首页下载、旧首页汇总、版本中心和增量目录读取已提交的 SQLite 数据。 [Backend 组成](./README.md)

首页与版本中心的 Windows 下载使用分体按钮。左侧直接下载完整安装包，右侧可选下载助手。签名助手通过 `Tool/ColorVisionSetup/ColorVisionSetup.exe` 发布，通过公共 `/download/` 下载。专用上传原子替换文件并提交 SQLite 元数据后才返回成功。后台 `setup_download_check` 首次导入固定旧路径，之后核对已发布助手的大小和修改时间。存储暂不可访问时保留原快照。

首页与版本中心使用 `usePhoneLayout`。视口宽度不超过 768 CSS 像素时，首页显示可用的 Android 下载，版本中心还显示 Android 版本列表和统计。较宽布局展示 Windows 下载，窗口尺寸变化会即时更新。Android 公共 API 与文件下载权限保持原契约。

## 同名compact在不同入口含义不同

`view` 去空白并转小写，只有compact进入紧凑路径；未指定或其它值沿原完整路径，不统一返回400。公共页的 `_parse_int` 对空值取默认、非法整数返回400、越界整数夹到上下限；这与插件API的越界拒绝策略不同。

| 入口 | 取数与输出 |
| --- | --- |
| `/api/site/home/downloads` | 首页首屏下载信息，只读 SQLite。首次索引尚未提交或数据库不可读时返回可重试的 503 |
| `/api/site/home` | 兼容首页发行和概览汇总。发行索引尚未提交或数据库不可读时返回可重试的 503 |
| `/api/site/home?view=compact` | 同一数据来源，使用限量发行读模型并只返回精简字段 |
| `/api/site/releases` | 从 SQLite 取得完整发行及归档数据，保留原响应字段 |
| `/api/site/releases?view=compact` | 在 SQLite 中独立分页 Windows 和 Android 归档，沿用最近成功的索引 |
| `/api/site/changelog?view=compact` | 仅省略原文/分析/timeline，仍返回整份渲染HTML；提供page或page_size时才进入分页分支 |
| `/api/site/updates` | 只读已提交的增量目录和发布版本。首次索引前或数据库不可读时返回可重试的 503 |
| `/api/site/tools` | SQLite 工具目录与 Spectrum 展示快照。空目录可用，索引尚未提交时返回 503 |

完整与紧凑版本列表都接受已建的空索引，并在后台核验报错时继续读取上次数据。首次索引尚未提交或数据库不可读时返回可重试的 503。

版本中心 compact 查询复用未筛选的归档总数和分组数，并按筛选条件计算可见数量。版本号、完整包及下载助手来自同一读事务。Windows 主推荐优先使用已提交版本的 EXE。Android 当前发行优先，缺少当前发行时可使用归档。

首页下载接口从同一 SQLite 读事务返回 `latest_release`、`latest_android_release` 和 `download_assistant`，选包规则与版本中心一致。发行记录含 `relative_path`、`version`、`size` 和 ISO 时间 `modified`。已建空索引或无可公开候选时对应字段为 `null`。关闭调度器的新实例可通过显式维护构建索引，Web ZIP 隔离预检会完成该步骤。

桌面 `GET /api/app/latest-version` 只读 SQLite `app_publication`。首次初始化从根 `LATEST_RELEASE` 导入。此后，正式上传根标记时校验相应安装包并提交版本记录，手工修改磁盘标记不会改变该接口结果。GET 支持 ETag，未完成初始化或数据库不可读时返回 503。兼容标记继续提供给旧路径。

顶层 `Update/` 文件通过正常上传登记。规范增量包发布后按 SQLite 当前版本计算保留范围，保留最高版本、各系列的 `.1`、以及已发布范围内最新的两个版本。发布和 `--prune-updates` 只清理已登记且仍匹配指纹的旧文件。初次导入和显式重建可收录历史文件，日常任务只核对已登记路径的大小和修改时间。其它上传按路径刷新对应索引。 [内置任务](./jobs.md)

## 发行归档：筛选总量、分页条数、当前包分开

Windows归档的 `major_minor`、`branch` 精确匹配，`kind` 大写化、`era` 小写化后筛选；这些筛选不限制当前包列表或Android归档。分页默认page=1/page_size=100、android_page=1/android_page_size=100；页号范围1–100000，页大小20–200。

紧凑接口通过 SQL 汇总总量并按版本数字键、modified、relative_path 倒序取 LIMIT/OFFSET，再把本页 Windows 条目分组。当前 Windows 和 Android 列表各最多100项。完整接口读取全量记录以保留历史客户端契约。

- `archive_visible_item_count` / `archive_visible_group_count` 是筛选后全部Windows归档数量；`archive_page_item_count` / `archive_page_group_count` 才是本页数量。
- 每组 `visible_count` 是全组筛选后总量，`page_item_count` 是本页切片长度，`visible_items` 只含本页条目；compact不重复一份组级items。
- Android归档独立页号、条数和总量，放在 `app_info.archived_android_releases`；不是Windows筛选的子集。
- 超出末页夹到最后有效页，无结果时有效页为1、total_pages为0。选项来自完整归档目录，而不是只来自本页。

同一响应的计数、条目和过滤项共享读事务。翻页请求各自取得新快照。正式上传逐个登记实际路径。历史迁移在首次或显式导入时纳入旧的散放和多层文件。归档移动的路径记录可用于重试恢复。 [内置任务](./jobs.md)

巡检按已登记的路径核对制品。普通历史目录或文件缺失时，将对应制品标记为不可用，其他路径继续核对。存储根访问失败、权限异常或历史路径出现别名时，巡检报错并保留已提交的可用性状态。

## 旧首页汇总与目录概览

旧首页从 SQLite 读取发行、目录概览、增量、工具、下载助手和文档摘要。发布记录提供 `latest_version`。旧首页的 `latest_release` 仍按已登记的当前 Windows 包选择，当前目录为空时再选归档。

精简发行视图最多取 6 个当前 Windows 条目和 4 个最近归档。增量预览取前 8 个规范包，摘要使用已登记的完整规范包列表。工具摘要使用前 8 个工具条目。

ZIP 准备和后台启动会导入缺失的 `home_overview_snapshot`。发行巡检每天核对一次公开根目录及其直接子文件数，读取失败时沿用已提交的快照。概览中的 `updated_at` 表示最近成功校验时刻。精简接口用概览生成近期变化，只在完整接口返回概览字段。文档摘要读取已有快照。 [文档索引和状态查询](./web-pages.md#文档索引和状态查询)

`update_packages` 按数字版本排序。`other_update_files` 和 `other_update_items` 描述已登记的顶层散装文件。已建立的空目录返回正常空列表。旧目录迁移在显式导入流程执行，同名文件只有内容一致时才合并。历史二进制下载可直接读取旧位置的对应文件。 [制品交付](./artifact-delivery.md#head-与指定版本下载的查找流程)

工具页读取已提交的目录和 Spectrum 卡片，空目录返回 200。目录索引未建立时返回 503 和重试间隔。`PUT /upload/Tool/<path>` 和 CVWindowsService 专用发布都在工具索引提交后返回 201。下载助手同时更新首页的独立发布记录。Spectrum 签名发布登记卡片，后台按周期复验，失败时保留已验证数据。Spectrum 独立更新与下载接口仍执行制品签名和目录检查。

## 更新日志按二级标题分页

分页要求 `view=compact` 且请求中出现 `page` 或 `page_size`。默认第 1 页、每页 20 段，每页范围 5–50，页号范围 1–100000。SQLite 按段落序号读取当页内容，渲染时保留原 Markdown 段间空行。查询无需读取 `CHANGELOG.md`，也无需写入渲染缓存。

分段逐行匹配 `##` 后的空白，非版本二级标题也计入 `changelog_total_entries`。前导文本仅随第一页返回。没有二级标题时总段数和页数为 0，第一页仍可包含正文。超出末页的页号夹到最后有效页。

上传 UTF-8 `CHANGELOG.md` 时一起提交原文、段落、完整 HTML、预览和分析。SQLite 提交失败时恢复原文件并返回 503，可重试同一文件。启动准备仅补齐缺失快照。日常发行巡检按同一固定路径核验，存储读取或解码失败时保留已提交内容。

无分页参数的 `compact` 返回完整 HTML 和 `latest_version`。完整响应还含原文、分析和发行时间线，时间线使用已提交的发行记录。`/api/app/changelog` 返回纯文本，已确认空内容时返回 404。快照未准备或数据库不可读时，清单接口返回可重试的 503。`/download/CHANGELOG.md` 仍下载原文件。

## Android更新清单：先选候选，再验证固定文件

`/api/android/update` 在一个 SQLite 读事务中选择已登记的当前 APK，按数字版本、修改时间取最大。选中项的路径必须严格为存储根下的 `ColorVision-Android-<version>.apk`。已完成清点且无合规候选时，返回 `schemaVersion=1, available=false, release=null`。选中的文件名不合规时也返回空清单。

成功清单返回 `version`、`filename`、已登记的字节数、`sha256` 和固定 `downloadUrl`。正式上传时计算摘要，摘要和发行记录一起提交。首次导入或升级补齐时只读当前选中的 APK，后台巡检按已登记路径验证。摘要匹配存储根、相对路径和文件指纹。索引或摘要尚未就绪时返回 503 和重试间隔，查询不遍历制品目录或读取 APK。

`/api/android/update/<version>/download` 从索引选取匹配版本的当前 APK，再核对路径、文件类型、大小和修改时间。文件缺失返回 404。已登记制品发生变化或存储暂不可用时返回 503。客户端仍校验下载字节的 SHA-256 和 APK 安装签名。清单缓存 60 秒，APK 响应缓存 300 秒。 [制品交付](./artifact-delivery.md#缓存、etag-与条件请求)

## 浏览目录与实际下载的可见性

`/api/site/browse[/<path>]` 和 `/download/<path>` 共用 `is_public_storage_path`：History、Plugins、Spectrum、Tool、Update整个目录前缀公开；根目录还允许CHANGELOG.md、LATEST_RELEASE及匹配固定ColorVision发行文件名的制品。它按路径而非逐文件manifest、签名或“发布成功”状态判断；不要把敏感资料放入这些公开目录。

非公开普通路径需要共用策略的 `files:manage`，允许有该权限的普通Session，不限于角色名admin；无权限时通常隐藏为404。Transfer先走独立file:transfer认证和浏览器challenge，不因普通存储权限自动放行。规范化、实际目标resolve及storage边界检查另行执行，公开路径规则不是放弃路径限制。

目录请求只枚举一层。完整当前目录先排除点开头名字，再按公开可见性、q名称不区分大小写包含匹配和 type 过滤；混合列表按目录优先和名称排序，单类型列表按名称排序。offset/limit 切片后用扫描的目录项构造当页记录，并为 Windows 重解析点查询目标元数据。q 最多100字符，type 为 all/directory/file，limit 默认200且夹到1–1000，offset 默认0且夹到0–100000。

`available_count` 是可见性过滤后、q/type前的条数，`total_count` 是q/type后分页前数量；summary只统计实际返回items及其中直接文件大小，不含目录递归大小。文件stat失败可能跳过条目，所以total_count不保证等于可成功读取的条目数。offset超过末尾返回空页而不夹回末页。

若目标本身是文件，接口直接返回is_file/name/subpath/download_url，不走目录参数校验，也不在这一步下载内容。隐藏名字的列表过滤不等于下载授权；列表或URL存在也不证明随后下载成功，文件可能变化或被清理。

文件管理 `/admin/files` 默认每页 50 项，通过 URL 保存 `path`、`q`、`type`、`offset` 和 `limit`。目录可按路径或面包屑打开，直接打开文件时显示下载按钮。前台与管理端刷新同一目录时保留上次成功结果，换目录时取消旧请求。

`relative_path`、`subpath` 和 `parent_subpath` 是原始相对路径。生成浏览链接、面包屑和下载 URL 时逐段编码并保留路径分隔符，文件名中的 `#` 和 `%` 随路径传递。

## 验证与排查


并行文件替换和失效 Android 候选需要结合现场数据诊断。排查时先确认索引是否已提交、文件是否可用，再选择刷新索引或维护文件的入口。
