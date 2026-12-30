---
generated_knowledge_index: true
search: false
editLink: false
prev: false
next: false
---

# Web 源码知识

> 自动生成的源码目录。修改主题 Markdown 的 `code_paths` 后运行 `node docs/.vitepress/scripts/knowledge.mjs generate`；不要手工编辑。

返回[知识总入口](../index.md)。只读与当前模块有关的主题，再核对其中的源码、测试和状态；`规划`、`历史`不代表当前能力。

以下关联用于按源码定位和变更复核，不是完整调用图或主题所有权。跨模块链接保留在地图中，网页侧栏只列地图入口。

## Web/ 根目录与跨模块关联 {#module-576562}

- [审计与部署记录：来源、查询与证据边界](../../02-developer-guide/backend/management-records.md) — `delivery.backend-records`
  Backend审计与NAS部署历史的来源、筛选total与summary统计、展示脱敏和保留边界；空审计可能是查询失败，历史成功不证明当前服务或完整恢复。

- [Web 本地启动与 NAS 部署](../../02-developer-guide/deployment/web.md) — `delivery.web-deployment`
  Web 本地启动与 Windows NAS 部署。源码目录构建可验证 ZIP，测试环境和生产复用同一制品，记录版本、健康检查与回退结果。

- [Web 历史性能基线 \[历史\]](../../02-developer-guide/backend/performance-baseline.md) — `delivery.web-performance-baseline`
  Web 的 2026-07-18 基线及后续补充测量，保留样本、方法和比较数字；不是当前部署性能、容量或测试状态。

## Web/Backend {#module-5765622f4261636b656e64}

- [Android 运维伴侣](../../02-developer-guide/backend/android-operations.md) — `delivery.android-operations`
  Android原生运维入口、现场HTTPS与固定签名中继的职责边界；连接、可见证据和操作授权不能互相替代。

- [HTTP 制品交付、完成计数与响应策略](../../02-developer-guide/backend/artifact-delivery.md) — `delivery.artifact-delivery`
  Backend HTTP制品交付的Range、完成事件、下载计数、Cache-Control/ETag、HEAD副作用与JSON gzip边界；服务端迭代完成不证明客户端落盘。

- [插件市场后端](../../02-developer-guide/backend/README.md) — `delivery.backend`
  Flask 后端的组成、配置、CLI 参数、管理入口与探测边界；--storage 不隔离配置或 SQLite，命令退出 0 仍须核对业务结果。

- [Web账号、角色与会话生命周期](../../02-developer-guide/backend/accounts.md) — `delivery.backend-accounts`
  Web 注册、权限、可选两步验证、改密与找回、登录会话及撤销。配置管理员和数据库账号的凭据与撤销机制不同。

- [许可证激活与设备名额](../../02-developer-guide/backend/activation.md) — `delivery.backend-activation`
  用户中心的可选许可证激活、TPM 离线凭据、在线租约和后台设备名额。

- [HTTP认证、API key与浏览器CSRF](../../02-developer-guide/backend/authentication.md) — `delivery.backend-auth`
  Backend HTTP凭据优先级、Session权限与API key scopes、key轮换失败副作用和浏览器CSRF；认证成功不等于端点授权或全流程完成。

- [反馈归属、查询与诊断附件下载](../../02-developer-guide/backend/feedback.md) — `delivery.backend-feedback`
  桌面和网页反馈的采集、续传、回执与账号归属。后台按权限检索完整描述、对照历史处理记录和预览诊断附件，脚本按服务端接收时间下载与核验。

- [Backend内置任务、执行记录与恢复](../../02-developer-guide/backend/jobs.md) — `delivery.backend-jobs`
  Backend内置任务的后台轮询、同步手动执行、SQLite单飞和启动恢复；禁用/停止不取消运行中handler，任务返回不证明历史落盘或副作用回滚。

- [访问统计、浏览器体验与性能观测](../../02-developer-guide/backend/observability.md) — `delivery.backend-observability`
  Backend HTTP访问、SPA体验与性能观测的统计口径、异步丢事件、每日HMAC关联边界、日界线和进程缓存；不等于真实人数或下载完成。

- [Backend Operations 中继与只读概览](../../02-developer-guide/backend/operations-relay.md) — `delivery.backend-operations`
  Backend Operations 的接口、身份与任务回执；区分在线、排队和执行完成，并说明加密快照的下载、消费与过期清理。

- [公共站点数据、分页与文件可见性](../../02-developer-guide/backend/public-data.md) — `delivery.backend-public-data`
  公共站点首页、发行、更新、日志、工具和 Android 清单查询已提交的 SQLite 索引。文件浏览按需读取制品目录。

- [审计与部署记录：来源、查询与证据边界](../../02-developer-guide/backend/management-records.md) — `delivery.backend-records`
  Backend审计与NAS部署历史的来源、筛选total与summary统计、展示脱敏和保留边界；空审计可能是查询失败，历史成功不证明当前服务或完整恢复。

- [反馈回归样本库](../../02-developer-guide/backend/regression-samples.md) — `delivery.backend-regression-samples`
  从反馈登记授权样本的外部编号，按算法和指定实测版本查待验证项。修改预期后保留旧结论，归档可恢复。

- [Backend保留配置、数据库快照与隐私清理](../../02-developer-guide/backend/backup-retention.md) — `delivery.backend-retention`
  Web 后台的保留策略、SQLite 快照、隐私清理和轮换。通过隔离副本演练数据库恢复，反馈附件、制品、配置和独立密钥另行验收。

- [客户与工位、验收基线及发布影响预演](../../02-developer-guide/backend/workstations.md) — `delivery.backend-workstations`
  客户与工位档案、更新设备号绑定、验收基线修订和发布影响预演。按已登记组件核对主程序、当前包与历史包的宿主要求。

- [CVWindowsService 服务包发布与选择](../../02-developer-guide/backend/cvwindowsservice.md) — `delivery.cvwindowsservice`
  CVWindowsService 服务包发布同步提交 SQLite 目录，元数据从索引查询，按版本下载定位一个制品。

- [文件中转、覆盖与公开分享](../../02-developer-guide/backend/file-transfer.md) — `delivery.file-transfer`
  Web文件中转与桌面云盘的匿名上传、续传、公开分享及过期规则；桌面保存本机队列，网页队列不持久化。

- [插件目录、详情投影与索引刷新](../../02-developer-guide/backend/plugin-catalog.md) — `delivery.plugin-catalog`
  插件市场列表、详情和版本探针从 SQLite 读取。制品发布和后台任务更新目录索引。

- [Web 页面与文档托管](../../02-developer-guide/backend/web-pages.md) — `delivery.web-pages`
  React 页面和 VitePress 文档的托管、开发代理、缓存、Brotli/gzip 与 Range 协商、旧分块恢复及文档索引；后台索引刷新不构建网页，也不证明已部署内容最新。

- [Web 架构与演进边界](../../03-architecture/components/web.md) — `platform.web-architecture`
  Web 的组成根、HTTP/服务/持久化边界、现有接口和架构检查；区分已实现约束、性能预算与后续演进目标。

- [Web 本地启动与 NAS 部署](../../02-developer-guide/deployment/web.md) — `delivery.web-deployment`
  Web 本地启动与 Windows NAS 部署。源码目录构建可验证 ZIP，测试环境和生产复用同一制品，记录版本、健康检查与回退结果。

## Web/Frontend {#module-5765622f46726f6e74656e64}

- [插件市场后端](../../02-developer-guide/backend/README.md) — `delivery.backend`
  Flask 后端的组成、配置、CLI 参数、管理入口与探测边界；--storage 不隔离配置或 SQLite，命令退出 0 仍须核对业务结果。

- [Web账号、角色与会话生命周期](../../02-developer-guide/backend/accounts.md) — `delivery.backend-accounts`
  Web 注册、权限、可选两步验证、改密与找回、登录会话及撤销。配置管理员和数据库账号的凭据与撤销机制不同。

- [许可证激活与设备名额](../../02-developer-guide/backend/activation.md) — `delivery.backend-activation`
  用户中心的可选许可证激活、TPM 离线凭据、在线租约和后台设备名额。

- [反馈归属、查询与诊断附件下载](../../02-developer-guide/backend/feedback.md) — `delivery.backend-feedback`
  桌面和网页反馈的采集、续传、回执与账号归属。后台按权限检索完整描述、对照历史处理记录和预览诊断附件，脚本按服务端接收时间下载与核验。

- [访问统计、浏览器体验与性能观测](../../02-developer-guide/backend/observability.md) — `delivery.backend-observability`
  Backend HTTP访问、SPA体验与性能观测的统计口径、异步丢事件、每日HMAC关联边界、日界线和进程缓存；不等于真实人数或下载完成。

- [审计与部署记录：来源、查询与证据边界](../../02-developer-guide/backend/management-records.md) — `delivery.backend-records`
  Backend审计与NAS部署历史的来源、筛选total与summary统计、展示脱敏和保留边界；空审计可能是查询失败，历史成功不证明当前服务或完整恢复。

- [反馈回归样本库](../../02-developer-guide/backend/regression-samples.md) — `delivery.backend-regression-samples`
  从反馈登记授权样本的外部编号，按算法和指定实测版本查待验证项。修改预期后保留旧结论，归档可恢复。

- [Backend保留配置、数据库快照与隐私清理](../../02-developer-guide/backend/backup-retention.md) — `delivery.backend-retention`
  Web 后台的保留策略、SQLite 快照、隐私清理和轮换。通过隔离副本演练数据库恢复，反馈附件、制品、配置和独立密钥另行验收。

- [客户与工位、验收基线及发布影响预演](../../02-developer-guide/backend/workstations.md) — `delivery.backend-workstations`
  客户与工位档案、更新设备号绑定、验收基线修订和发布影响预演。按已登记组件核对主程序、当前包与历史包的宿主要求。

- [CVWindowsService 服务包发布与选择](../../02-developer-guide/backend/cvwindowsservice.md) — `delivery.cvwindowsservice`
  CVWindowsService 服务包发布同步提交 SQLite 目录，元数据从索引查询，按版本下载定位一个制品。

- [文件中转、覆盖与公开分享](../../02-developer-guide/backend/file-transfer.md) — `delivery.file-transfer`
  Web文件中转与桌面云盘的匿名上传、续传、公开分享及过期规则；桌面保存本机队列，网页队列不持久化。

- [Web 页面与文档托管](../../02-developer-guide/backend/web-pages.md) — `delivery.web-pages`
  React 页面和 VitePress 文档的托管、开发代理、缓存、Brotli/gzip 与 Range 协商、旧分块恢复及文档索引；后台索引刷新不构建网页，也不证明已部署内容最新。

- [Web 架构与演进边界](../../03-architecture/components/web.md) — `platform.web-architecture`
  Web 的组成根、HTTP/服务/持久化边界、现有接口和架构检查；区分已实现约束、性能预算与后续演进目标。

- [Web 本地启动与 NAS 部署](../../02-developer-guide/deployment/web.md) — `delivery.web-deployment`
  Web 本地启动与 Windows NAS 部署。源码目录构建可验证 ZIP，测试环境和生产复用同一制品，记录版本、健康检查与回退结果。
