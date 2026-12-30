---
knowledge_id: "delivery.backend-regression-samples"
knowledge_type: "topic"
status: "current"
summary: "从反馈登记授权样本的外部编号，按算法和指定实测版本查待验证项。修改预期后保留旧结论，归档可恢复。"
aliases: ["回归样本库", "回归样本", "登记样本", "记录回归", "regression_samples", "regression_events", "/api/admin/regression-samples", "definitionRevision"]
code_paths: ["Web/Backend/db/field_support_schema.py", "Web/Backend/db/schema_version.py", "Web/Backend/db/repositories/regression_samples.py", "Web/Backend/services/regression_samples.py", "Web/Backend/routes/regression_samples.py", "Web/Backend/routes/admin_api.py", "Web/Backend/routes/public_pages.py", "Web/Frontend/src/components/FeedbackReview.tsx", "Web/Frontend/src/components/RegressionSamples.tsx", "Web/Frontend/src/components/RegressionSamples.css", "Web/Frontend/src/components/RegressionSampleEditor.tsx", "Web/Frontend/src/pages/FeedbackPage.tsx", "Web/Frontend/src/services/regressionSamples.ts", "Web/Frontend/src/types/site.ts", "Web/Frontend/src/utils/auditLog.ts", "Web/Frontend/src/utils/regressionSamples.ts"]
related: ["delivery.backend-feedback", "delivery.backend", "delivery.backend-auth", "delivery.backend-retention"]
---

# 反馈回归样本库

一条现场反馈可以产生多条回归用例。Web 登记算法、外部样本编号和可验证的预期，原图由现有样本库保管。编号只作文本查找，服务端不会从编号打开文件或访问网址。仅登记已获授权的样本，避免在说明里粘贴原图、密码、内部路径或客户身份信息。

## 从反馈登记和复测

1. 在[反馈收件箱](./feedback.md)打开反馈详情，选“回归样本 → 登记样本”。填写算法、编号、复测条件和判定标准。可沿用或修改该反馈的修复版本。相同反馈、算法和编号只登记一次，包括归档记录。
2. 在收件箱工具栏打开“回归样本库”，输入算法和计划验证的实测版本，查询待验证、未通过或受阻项。可复制本页样本编号到现有样本库取图，或复制带预期、修复版本和实测情况的本页回归清单，按原有算法流程运行。
3. 在“记录回归”填写实际运行版本，按现场结果选通过、未通过或受阻。后两种须填写实际现象或受阻原因。在“历史”核对当时的预期、实测、操作者与北京时间。样本结果与原机回访、反馈解决状态相互独立。

修复版本是计划修复的标记。实测版本按输入的整个文本匹配，不推断其他版本是否包含修复。未指定实测版本时显示当前定义下最近登记的结果。指定后只看该版本的最近一次。修改样本内容会产生新定义，原有结果仍可回看，当前定义要重新验证。归档后禁止写入结果，恢复后沿用原有定义。

## 存储和接口

后台 schema v33 起，`regression_samples` 记录当前定义和版本号，`regression_events` 追加修改、归档、恢复和结果。登记时必须找到唯一的反馈，登记后不允许替换 `feedbackId`。反馈目录与数据库分别备份。若原反馈已移走，先核对存储与反馈编号，样本历史仍保留。

所有路径均在 `/api/admin/regression-samples` 下。需要全量反馈权限。读取允许 `feedback:read` 或 `feedback:manage`，写入要求 `feedback:manage`。普通账号不能凭本人反馈读取内部样本。浏览器写操作遵守 [CSRF 规则](./authentication.md)。

| 请求 | 行为 |
| --- | --- |
| `GET` | 精确筛选 `feedbackId`、`algorithm`、`target`、`outcome`。可选 `query` 按字面检索编号、反馈号、算法、预期或修复版本。默认在用，`archived=true` 只看归档。分组数量先于结果状态筛选和分页计算 |
| `POST` | 提交 `feedbackId`、`sampleRef`、`algorithm`、`expected` 和可选 `fixedVersion` |
| `PUT /<id>` | 提交 `revision` 加完整定义，或仅加布尔值 `archived`。相同内容不重复记历史 |
| `POST /<id>/results` | 提交 `revision`、`testedVersion`、`outcome`（`pass`、`fail`、`blocked`）及 `observed`。待验证 `pending` 由查询产生 |
| `GET /<id>/history` | 按修订号倒序回看事件，结果按 `definitionRevision` 关联当时的定义。列表和历史均支持 `limit`（1–25，默认 10）、`offset` |

每次变更在同一 SQLite 事务内检查修订号并写入事件与审计。409 时检查编号是否重复、是否归档及其他人刚写入的记录。重新核对最新定义后再提交，不能盲目重放旧结果。审计只标识样本和修订号，不复制预期和实测正文。
