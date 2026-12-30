---
knowledge_id: "delivery.backend-workstations"
knowledge_type: "topic"
status: "current"
summary: "客户与工位档案、更新设备号绑定、验收基线修订和发布影响预演。按已登记组件核对主程序、当前包与历史包的宿主要求。"
aliases: ["客户与工位", "工位档案", "工位换绑", "验收基线", "发布影响预演", "插件选包", "workstation_revisions", "/api/admin/workstations", "ReleasePreview"]
code_paths: ["Web/Backend/db/workstations_schema.py", "Web/Backend/db/schema_version.py", "Web/Backend/db/repositories/workstations.py", "Web/Backend/db/repositories/workstation_catalog.py", "Web/Backend/services/workstations.py", "Web/Backend/services/workstation_impact.py", "Web/Backend/routes/admin_api.py", "Web/Backend/routes/workstations.py", "Web/Frontend/src/layouts/AdminLayout.tsx", "Web/Frontend/src/pages/DeviceListPage.tsx", "Web/Frontend/src/pages/DeviceUpdateDetailPage.tsx", "Web/Frontend/src/pages/PublishPage.tsx", "Web/Frontend/src/pages/WorkstationsPage.tsx", "Web/Frontend/src/pages/WorkstationsPage.css", "Web/Frontend/src/components/WorkstationDrawer.tsx", "Web/Frontend/src/components/WorkstationEditors.tsx", "Web/Frontend/src/components/WorkstationImpact.tsx", "Web/Frontend/src/services/workstations.ts", "Web/Frontend/src/types/workstations.ts", "Web/Frontend/src/utils/workstations.ts", "Web/Frontend/src/components/FeedbackReview.tsx", "Web/Frontend/src/utils/auditLog.ts"]
related: ["delivery.backend", "delivery.backend-feedback", "delivery.backend-observability", "delivery.plugin-catalog", "delivery.backend-auth"]
---

# 客户与工位、验收基线及发布影响预演

从「设备管理 → 客户端设备 → 客户与工位」进入档案。在「发布中心」或「客户端设备」点击「发布影响预演」可跨工位选择候选版本。读取要求 `updates:history:read` 及全量反馈读取权限（`feedback:read` 或 `feedback:manage`），建档、修改、归档和验收还需 `feedback:manage`。普通用户的个人反馈权限不适用。接口沿用[管理端鉴权与浏览器写入保护](./authentication.md)。

## 如何建档和换机

1. 按客户、项目、工位名称新建档案。在用档案的这三项组合忽略大小写后必须唯一。名称直接保存在工位及各次修订中。修改单个工位的客户或项目不会批量重命名其他档案。
2. 人工核对更新设备号。可先留空，或从有更新或反馈记录的设备中选择一个完整设备号。单个设备号同一时间只能绑定一个在用工位。设备详情若按机器名和 IP 合并显示，工位链接仅指向显示的设备号。现场归属不能按同名电脑、同 IP、远程终端、许可证或 Web 账号推断。
3. 在「登记验收基线」确认现场日期、主程序版本、项目包或插件 ID 和版本、模板标识及验收记录。组件和模板各限 64 项。组件 ID 忽略大小写、不得重复，版本使用 2 至 4 段十进制数字。清单允许留空，未登记项含义为未知。备注不要包含凭据、远程控制口令或无关个人资料。
4. 设备号变更、客户或项目变更、归档及恢复会清空当前基线。只改工位名或备注保留原基线。换机后重新核对设备号和验收结果。归档释放设备号，历史修订中的原设备号仍可追溯。每次验收追加一条记录，最后登记的一条为当前基线，现场验收日期与后台登记时间分别保留。

从原反馈或设备详情可按完整设备号进入工位档案。「设备上报与差异」读取[更新记录](./observability.md)，包括最近成功主程序查版时的运行版本、各组件最近安装完成和回执接收时间。改工位名或备注保留绑定时间 `boundAt`。换绑、恢复或改客户和项目时重新起算。

工位列表、详情和预演保留绑定前的设备历史，单独标注早于本次绑定、早于验收登记或时间待核对的记录，不将其提示为当前版本偏差。差异提示采用后台登记时间，便于区分补录的现场验收日期。下载完成不能证明安装完成，安装回执也不能证明当前正在运行。查阅「同设备反馈」或「设备更新历史」可检查该号码的完整记录。

## 预演的范围和判断

- 不指定工位时按在用工位分页。可限定客户、项目全名或输入工位关键词。指定组件后先按验收清单过滤，再分页。总数、已登记基线数、已登记该组件数均按整个筛选范围统计。缺少清单或未登记组件的工位不能推断是否受影响。
- 目标主程序留空时逐工位使用验收版。指定目标后单独展示主程序升降、当前验收包能否继续使用、候选包最低宿主要求及更高兼容版本。针对单个组件可展开当前包和历史包，也可指定目标主程序、组件 ID 和试算起始版本单独选包。手动试算不计入工位数量。
- 目录模式读取已提交的[插件索引](./plugin-catalog.md)，按数字版本降序。按下载路径 `<ID>-<版本>.cvxp` 匹配，优先主目录，随后是历史目录。同版副本按一个下载地址展示。主目录空包不回退。非规范路径、空包、同版副本哈希、大小或最低宿主要求冲突、多个副本尚未核验时，不作为可升级包或备选包。预演不重新打开磁盘制品，仍需核对索引新鲜度和实际文件。
- 升级候选必须高于起始版，且目标主程序满足最低宿主要求。要求为空表示未声明下限。要求格式异常、索引未就绪、发布待恢复或 ID 有歧义时提示核实。若发布指针缺少对应文件记录，单独提示可能的桌面回退，不能据此认定文件可用。
- 桌面批量查版先按组件 ID 精确查询，返回比已装版本更新的发布指针才继续选择安装包。目录中仍有高版本，但 ID 大小写不一致、指针无效或已回撤时，提示仅可手动比较。拟发布包按给定假设计算。
- 拟发布模式使用手填候选版本及最低主程序要求。已发布版本可展开变更说明，升级时取验收版之后至目标版的已有条目，降版时只取目标条目。预演不会接触现场设备、上传、推送或改变发布指针。包的宿主版本检查无法替代现场模板、算法与依赖验证。

## 管理接口与排查

接口前缀为 `/api/admin/workstations`，响应禁止缓存。档案写入与追加修订在同一数据库事务内完成，审计详情只记修订号。旧页面持有的 `revision` 过期、名称或设备冲突会返回 409，保留输入并刷新核对后再提交。

| 方法与相对路径 | 用途 |
| --- | --- |
| `GET` / `POST` 根路径 | 按 `customer`、`project`、`query`、`deviceId`、`archived` 查询或建立档案。每页最多 50 条 |
| `GET` / `PUT /{id}` | 读取档案和分页历史，或提交完整档案及修订号。归档单独修改 `archived` |
| `POST /{id}/baselines` | 提交 `revision`、`acceptedOn`、`appVersion`、`components`、`templates`、`notes` |
| `GET /catalog` | 主程序发布版、客户项目建议及组件候选。指定 `componentId` 可查看最新 100 个包，更早版本可直接填写 |
| `GET /impact` | 按 `id`、客户、项目或关键词限定工位。版本参数有 `hostVersion`、`componentId`、`targetVersion`、`currentVersion`。只有 `planned=true` 可指定 `minimumHost`。每页最多 10 个工位 |

现场复核应选一对同名同出口的不同设备号，确认换绑后上报不会串用，旧验收记录仍能回溯。预演时选一个最新包受最低宿主限制、历史包可用的组件，核对备选版本与桌面更新预览。没有验收清单的工位应明确计入未知范围。
