---
knowledge_id: "delivery.plugin-catalog"
knowledge_type: "topic"
status: "current"
summary: "插件市场列表、详情和版本探针从 SQLite 读取。制品发布和后台任务更新目录索引。"
aliases: ["插件市场索引", "插件目录", "插件详情", "历史包分页", "hashPending", "plugin_index", "package_index", "plugin_catalog_state", "MarketplaceCatalogService", "MarketplaceDataService", "refresh_plugin_index", "refresh_all_plugin_index", "plugin_catalog_signature", "read_plugin_latest_versions", "view=compact", "view=update"]
code_paths: ["Web/Backend/marketplace_api_routes.py", "Web/Backend/services/marketplace_api.py", "Web/Backend/marketplace_services.py", "Web/Backend/services/plugin_index.py", "Web/Backend/services/plugin_package_requirements.py", "Web/Backend/services/plugin_icon_snapshot.py", "Web/Backend/plugin_marketplace.py", "Web/Backend/catalog_view_models.py", "Web/Backend/plugin_queries.py", "Web/Backend/services/app_latest_version_cache.py", "Web/Backend/services/storage_events.py", "Web/Backend/services/scheduler.py", "Web/Backend/db/repositories/index_state.py"]
related: ["delivery.backend", "delivery.artifact-delivery", "plugins.model", "plugins.getting-started"]
---

# 插件目录、详情投影与索引刷新

本页说明 Backend 的插件查询和索引更新。`marketplace_api_routes.py` 解析 HTTP 参数，`MarketplaceCatalogService` 组织响应，`MarketplaceDataService` 查询索引。启动与数据库落点见 [Backend 组成](./README.md)。

## 文件是制品来源，索引是读取副本

`plugin_index` 保存插件摘要及 README/CHANGELOG，`package_index` 保存各版本和 hash，`plugin_package_requirements` 按路径和指纹保存宿主要求。`plugin_catalog_state` 为当前制品根记录已完成的全量清点，包括已核实的空目录。`index_state` 单独记录近期刷新、目录签名和错误。

| 读取入口 | SQLite 查询 |
| --- | --- |
| 列表 / 分类 | `get_request_plugin_catalog` 读取未删除插件的摘要和下载总数 |
| 单插件详情 | 从同一事务读取插件、未删除的包及各版本对应的宿主要求 |
| 版本探针 | `read_plugin_latest_versions` 按请求的插件 ID 查询当前版本 |

首次索引待建、数据库不可读或详情响应需要的宿主要求仍待核实时，接口返回 503、`Retry-After: 5` 和 `Cache-Control: no-store`。已核实的空目录返回空列表，未登记的插件详情返回 404。后台遇到制品盘离线时保留已提交的索引。打开实际下载、旧图标地址和文件浏览仍可能访问制品盘。

## 列表过滤与分页

`GET /api/plugins` 接受 `Keyword/keyword`、`Category/category`、`Author/author`、`SortBy/sort`、`SortOrder/sortOrder`、`Page/page`、`PageSize/pageSize`；同组优先读取前者。页号至少1，页大小1–100，默认1/20；非法整数或越界值返回400。排序允许 updated/name/downloads 与 asc/desc，兼容排序别名由 `normalize_catalog_sort` 维护，不是任意列名。

查询先取全部摘要，再在 Python 中过滤、排序和分页。关键词在 name/id/description/author 中做不区分大小写的包含匹配，category 为不区分大小写的相等匹配，author 为包含匹配。超过末页会夹到最后一页；无结果时 page=1、totalPages=0。`categories` 来自未过滤目录。

桌面市场一次刷新使用同一来源，全部页面请求成功后才更新列表和包名建议。列表行记住所属来源，详情、版本和包请求沿用该来源。切换来源后，旧列表仍按原来源取详情，刷新成功后同名选中行随新列表更新。开始加载选中行的详情时清空旧详情。同一来源遇到暂时的 HTTP 或连接错误时，仍显示上一次完整的列表和选中项，错误显示在页头。

网页 `/plugins` 的每张插件卡片提供“下载最新版”，使用列表中的 `pluginId` 和 `latestVersion` 直接链接既有 `/api/packages/<plugin_id>/<version>` 下载入口，无需进入详情页；缺少版本时禁用下载。按钮下载的是当前列表所显示的版本，页面打开后新发布的版本需刷新列表取得。详情入口继续用于说明、更新日志和历史版本。

网页列表和详情请求同源图标时带 `indexed=1`，只读 SQLite 的 `plugin_icon_snapshot`。索引缺失或图标超过 2 MiB 时显示占位图。发布或刷新先选择独立 `PackageIcon.png`，否则从已登记的版本包读取。后台会补齐旧索引的图标，暂时读取失败时保留已提交的快照。图标支持 `ETag`、`Last-Modified`、`HEAD` 和条件请求。

桌面端以提供插件详情的服务解析 `/plugins/<id>/icon`，按解析后的绝对 URL 复用已加载图标。旧版服务返回的绝对 URL 可直接加载。图标无法解析或读取时显示默认图标。

## full、compact、update 是不同响应投影

`GET /api/plugins/<id>` 从同一 SQLite 快照读取插件和版本，按 `view` 构造响应。未指定或未知 view 时使用 full。

| view | 输出差异 |
| --- | --- |
| full | 插件级原始 README/CHANGELOG 与渲染 HTML，全部当前和历史版本 |
| compact | 省略原始 `readme/changelog`，保留完整 `readmeHtml/changelogHtml`；只对 `archivedVersions` 切页，`versions` 仍保留全部当前包 |
| update | 省略 README/HTML 等展示字段，保留插件级 `changelog` 和当前/历史版本元数据；历史版本不分页 |

compact 的 `archive_page`/`archivePage` 接受1–100000，`archive_page_size`/`archivePageSize` 接受5–100，默认1/20。只有 compact 校验这些参数。后端使用完整历史列表计算 `historicalPackageCount`，并将 `archivedPage` 夹到有效范围。并行发布后下一页集合可能变化。

当前/历史包各自按 `package_sort_key` 的数字版本等键排序。当前发布优先使用插件级 `requiresVersion`，其它版本使用各自 CVXP 清单中已登记的要求。清单明确写入的空字符串仍有效，确认没有可解析的要求时沿用插件级要求。compact 只检查全部当前包和本页历史包的宿主要求是否齐备，被翻到的历史页可在相应记录补齐后重试。full 和 update 需要全部版本的宿主要求。发布和后台索引负责读取并核实制品。版本行的 `downloadCount` 固定为0，总下载数来自独立统计。full/compact 的版本行将 `changeLog/changeLogHtml` 保留为 null，避免重复整份日志。

## hash、刷新与完成边界

单插件 `refresh_plugin_index` 从磁盘构造摘要，准备包 hash、宿主版本要求和图标快照，再用一个数据库事务更新这些索引记录。包内 README 和 CHANGELOG 补充缺失的独立文件。同插件的写入按进程内锁串行。正式发布总会重新读取本次包的 SHA-256 和宿主要求，其它包可按修改时间和大小复用已核验信息。

全量 `refresh_all_plugin_index` 使用非阻塞的进程内全量锁；已有全量刷新时返回 `status=skipped, reason=refresh_in_progress`，不是等待已有任务完成，也不防止其它进程或单插件发布同时修改。

- 首次清点和显式全量刷新逐插件写入。周期检查复用已清点的指纹，只刷新需要更新的插件。各插件独立提交。
- 插件目录不可读时保留已提交的记录。初次和末次清点都确认缺失的插件，在插件写入锁内再次核对后标记删除。
- 刷新或标删失败进入 `errors`，并更新 `index_state.last_error`。当前制品根的上次成功清点仍有效。
- 前后签名一致且各条目完成后登记全量清点。扫描中变化时保留扫描前签名，让下一次周期检查发现差异。
- `plugin_summary_signature` 只检查元数据文件和当前/History 包的名字、大小、mtime_ns，不打开包做内容哈希。它可发现常规同名覆盖，但不能保证检测大小和时间戳都未变的内容变化。

缺失 hash 在刷新阶段计算。签名变化但新 hash 计算失败时会清除旧 hash，详情标记 pending。巡检即使读到相同目录指纹，也会补齐仍缺少完整性记录的包。公开查询只读取上次提交的数据。

### 谁会触发刷新

`startup_index_check` 在调度线程启动后执行。尚未完成全量清点，或者活跃包缺少 hash 或文件指纹时执行全量刷新。其余情况按索引补齐图标和宿主要求。`plugin_index_check` 默认每天核对目录指纹。旧版签名首次升级时重新清点，之后只读取有变化或资料待补齐的插件制品。正式发布同步更新索引。ZIP 安装器负责初始化缺失的目录。关闭调度且未使用 ZIP 安装器时，可手动刷新完成首次清点。

正式脚本通过 `PUT /upload/Plugins/<id>/<id>-<version>.cvxp` 先上传制品。服务端把完整文件从暂存目录替换到下载路径，然后可按确切版本下载它。首次上传的插件在提交版本指针后才出现在目录中。保留策略会保住现有 `LATEST_RELEASE` 指向的当前文件。同版本已归档时，重传须与归档文件的 SHA-256 一致。

随后 `PUT /upload/Plugins/<id>/LATEST_RELEASE` 在同一插件写入锁内更换版本指针，检查包的完整性与兼容信息，提交 SQLite 后返回 201。缺少有效包返回 409。索引暂不可用时返回 503 并恢复旧指针，已上传的包保留供重试。

网页的 multipart 入口 `POST /api/packages/publish` 接受 `PluginId`、`Version` 和文件字段 `package`。服务端先暂存文件，在插件写入锁内处理制品、清单、变更说明、图标和归档，再提交 SQLite。正常失败路径会恢复替换或移动过的文件。索引暂不可用时返回可重试的 503，归档内容冲突等问题返回 409。上传较早的版本只新增对应包和索引条目，保留当前版本指针及其发布资料。认证与下载计数分别见 [HTTP 认证](./authentication.md) 和 [HTTP 制品交付](./artifact-delivery.md)。

网页发布在变更文件之前把恢复记录写入 SQLite，提交目录索引时在同一事务中标记发布已提交。服务启动时，独立后台线程恢复尚未提交的文件或清理已经提交的暂存文件。线程每 30 秒检查一次，禁用任务调度时也运行。没有待恢复记录时只查本地数据库。恢复推迟期间已提交的目录仍可查询，插件巡检保留旧索引，受影响插件的制品下载和写入返回可重试的 503。`/api/ready` 报告待恢复，`/api/ready?scope=public` 根据已提交的目录判断公开查询是否就绪。

## 版本探针

`GET /api/plugins/<id>/latest-version` 返回纯文本或 404。`POST /api/plugins/batch-version-check` 要求 PluginIds/pluginIds 为列表，逐项返回 ok/missing/invalid。安全 ID 去重后在一个 SQLite 事务查询，响应保留原顺序和重复项。成功响应设置短期 public 缓存头。

桌面客户端仍兼容省略 `status`、只返回已找到版本的旧服务。检测到新版状态字段后，缺请求项或无效状态按本次查询失败处理，允许回退到相同来源和插件 ID 集合的最近一次成功结果。
