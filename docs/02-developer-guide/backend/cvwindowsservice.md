---
knowledge_id: "delivery.cvwindowsservice"
knowledge_type: "topic"
status: "current"
summary: "CVWindowsService 服务包发布同步提交 SQLite 目录，元数据从索引查询，按版本下载定位一个制品。"
aliases: ["CVWindowsService服务包发布", "服务包最新版本", "CVWS", "CVWS_PACKAGE_RE", "cvws_catalog_state", "cvws_package_index", "choose_target_filename", "CvwsPublishPanel", "getCvwsContext", "publishCvwsPackage"]
code_paths: ["Web/Backend/routes/cvws_api.py", "Web/Backend/cvwindowsservice_publish.py", "Web/Backend/services/cvws_catalog.py", "Web/Backend/services/storage_events.py", "Web/Backend/storage_paths.py", "Web/Backend/routes/artifact_delivery.py", "Web/Backend/app_setup.py", "Web/Backend/config_loader.py", "Web/Frontend/src/pages/PublishPage.tsx", "Web/Frontend/src/services/site.ts", "Web/Frontend/src/types/site.ts", "Web/Frontend/src/utils/permissions.ts"]
related: ["delivery.backend", "delivery.backend-public-data", "delivery.backend-auth", "delivery.artifact-delivery", "plugins.windows-service"]
---

# CVWindowsService 服务包发布与选择

`routes/cvws_api.py` 与 `cvwindowsservice_publish.py` 管理 Backend 制品根目录下的 `Tool/CVWindowsService`，不是 WindowsServicePlugin 自身的 `.cvxp` 发布。服务端保存包、选择下载文件，不安装 Windows 服务、不执行 SQL，也不验证包能否运行；本机下载、安装、数据库迁移和旧工具入口见 [WindowsServicePlugin](../../04-api-reference/plugins/standard-plugins/windows-service.md)。

这里的发布 API 会公开文件并可能改变 `LATEST_RELEASE`；文档验证不授权上传、修改存储或安装服务。Backend 的配置/数据库不随 `--storage` 隔离，前提见 [Backend 组成](./README.md)。

## 元数据查询与下载选包

以下四个入口公开访问。元数据 GET 只读 SQLite，目录尚未建立或数据库暂不可读时返回 503 和 `Retry-After: 5`。已确认的空目录返回空列表。

| 入口 | 数据来源与选择规则 |
| --- | --- |
| `GET /api/tool/cvwindowsservice/releases` | 返回已提交的 `latestVersion/packages/count`，没有分页 |
| `GET /api/tool/cvwindowsservice/latest-version` | 只查已提交的 latest 文本。文本为空时返回 404 |
| `GET /api/tool/cvwindowsservice/context` | 从同一索引返回 `latest_version/packages/package_count/tool_dir_display` 等页面字段 |
| `GET /api/tool/cvwindowsservice/download/<version>` | 从 SQLite 选择同版本最大数字 suffix，解析并打开选中的一个文件 |

巡检枚举直接子项，登记符合 `CVWindowsService[x.y.z.w][-数字后缀].zip` 或历史 `.rar` 的常规文件，匹配不区分大小写。条目含文件名、版本、suffix、大小、修改时间和精确下载 URL。制品扫描失败时保留上次提交的快照。

列表只按版本的四段数字倒序，同版本不再按 suffix 或修改时间排序，平局保持目录枚举顺序。`LATEST_RELEASE` 则是去首尾空白的 UTF-8 文本，没有版本格式、对应包存在性或单调递增检查；它可能指向旧版、缺失包或非版本文本。不能用列表第一项证明指针有效，也不能把 count 当成去重版本数。

专门下载先用 `is_safe_version` 检查数字和点的形式，未通过返回 400。版本按字符串精确匹配。无 suffix 按 0，`-0522` 按 522，ZIP 与 RAR 一起比较，相同 suffix 保留索引中的扫描顺序。版本未登记或文件已移除时返回 404。

列表的 `downloadUrl` 指向精确文件名。按版本 URL 在新增更大 suffix 后可以选择另一份内容。下载选包后经过通用的 `resolve_storage_file` 检查制品根边界。

选定文件后走 [HTTP制品交付](./artifact-delivery.md)，支持其条件响应/Range 规则；本路由没有传 `on_completed`，构造 `ArtifactDownloadEvent` 不会自行增加插件完成下载统计，更不证明客户端收到或安装成功。

## 发布提交和存储巡检

服务包列表和版本指针登记在 `cvws_catalog_state` 与 `cvws_package_index`。ZIP 首次部署和启动准备缺失的索引，工具巡检定期核对指针和包元数据。磁盘目录指纹相同也会检查服务包，因同名覆盖和指针原地更新可能不改变目录时间。ZIP 安装器升级自旧版时会协调旧进程停止后的最终快照。

`/api/site/tools` 读取工具目录。发布与巡检共用刷新锁，服务包目录和工具目录在同一 SQLite 事务提交。专门发布提交失败时移除本次新增包、恢复原指针，并返回可重试的 503。恢复失败返回 500，由维护者核对文件状态。兼容 `PUT /upload/Tool/CVWindowsService/…` 也在登记后返回成功。 [公共站点读模型](./public-data.md)

## 发布权限、字段与内容验证边界

`POST /api/tool/cvwindowsservice/publish` 要求 `release:publish`，允许具有实时权限的普通 Session，并沿共用策略接受管理员 Session、配置 Basic 或相应 Bearer；不是统一上传装饰器的 `plugin:publish`。凭据优先级、401浏览器挑战、403 `insufficient_scope` / `password_change_required` 和 CSRF 见 [HTTP认证](./authentication.md)。

请求是 multipart，文件字段 `package`；无文件/无文件名、扩展名不是 `.zip`、无法取得版本或版本格式不符返回400。全应用 `MAX_CONTENT_LENGTH` 为500 MiB，请求体含 multipart 开销；这不是每个 ZIP 解压后的大小上限。此链路只校验文件名/版本，不打开 ZIP，不检查 magic、CRC、解压路径、服务根目录、CommonDll、exe FileVersion 或签名。测试的成功样本也包含 `b"PKdata"`，不能称为完整服务包验收。

- `version` 先 strip；非空时使用四段数字校验。为空才从官方 ZIP 名推断，不猜任意 `service-1.2.3.4.zip` 中的数字；非官方 ZIP 可以显式提供版本后上传。
- `set_latest` 省略时默认 `"true"`；只 lower、不 strip，`1/true/yes/on` 为真，其余为假。因此省略不等于取消设置；`" true "` 也不等于真。
- 官方文件名与显式 `version` 必须一致，冲突时返回 400。

## 文件名冲突与部分成功

`choose_target_filename` 优先保留未占用的官方原名，即使同版本已有更高 suffix。原名冲突或为非官方名称时，枚举同版本 ZIP 和 RAR，按最大数字 suffix 加一。专门发布持工具刷新锁并以排他方式创建包，使用原子替换更新版本指针。

写入制品与版本指针后构造目录快照，提交 SQLite，再由该快照生成 201 响应。响应丢失后重传可能生成另一份后缀包。

成功201包含 `message/latestVersion/result/releases`，其中 `result.isLatest` 只是本次 `set_latest` 布尔值：未要求写指针但版本恰等于现指针仍可为false；并发发布后指针也可已改变。它不是“该文件是此版本下载胜者”“全站已刷新”或“所有客户端可用”的证明。这里也没有发行版本只能升不能降的门禁。

历史 `PUT /upload/<path>` 属于 `marketplace_api_routes.py::legacy_upload` 管理的通用存储上传链。专门发布接口的字段、冲突重命名、版本指针和权限规则各自在所属接口解释。

## 网页调用与本机安装分层

React `PublishPage.tsx::CvwsPublishPanel` 在 `getAdminPublishCapabilities().publishReleases` 为真时展示。它加载 `getCvwsContext`，默认勾选“设为最新版本”，提交文件和两个表单字段；表格下载按钮使用条目的精确 downloadUrl。表格分页只是客户端显示，不使 context 成为服务端分页 API。

提交成功后页面提示“服务包已发布”、清空所选文件/版本并重新加载 context；`load` 吞掉错误，故刷新失败可留下旧列表而不把提交判为失败。上传进度、成功提示和页面的“当前版本”分别来自不同阶段，都不验证 Windows 端安装。`FilesPage` 的路径输入只提供 `Tool/CVWindowsService` 示例，走通用 browse，不能当作专门发布消费者。

## 验证与诊断

部署前分别检查省略 `set_latest` 与显式传 `false`，核对占名、版本冲突、目录可读及发布失败后的恢复。真实服务安装须独立验收。

排查时核对已提交版本、包列表、按版本选择的文件以及实际安装状态。获得目标存储与发布授权后再考虑重传或修改指针。
