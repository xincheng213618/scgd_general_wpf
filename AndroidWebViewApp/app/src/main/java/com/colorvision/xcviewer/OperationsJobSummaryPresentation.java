package com.colorvision.xcviewer;

import org.json.JSONArray;
import org.json.JSONObject;

final class OperationsJobSummaryPresentation {
    private OperationsJobSummaryPresentation() {
    }

    static String summaryText(JSONObject payload) {
        JSONArray jobs = payload.optJSONArray("jobs");
        if (jobs == null || jobs.length() == 0) {
            return "当前没有运维作业。\n\n手机端只显示固定目标、审批时间线与证据类型，不显示内部输入或收据 ID。";
        }

        StringBuilder text = new StringBuilder();
        text.append("安全作业摘要：").append(payload.optInt("count", jobs.length())).append(" 个");
        int maximum = Math.min(jobs.length(), 12);
        for (int index = 0; index < maximum; index++) {
            JSONObject job = jobs.optJSONObject(index);
            if (job == null) {
                continue;
            }
            text.append("\n\n").append(index + 1).append(". ")
                    .append(job.optString("title", "运维作业"))
                    .append("\n目标：").append(job.optString("target", "固定运维能力"))
                    .append("\n状态：").append(jobStatusLabel(job.optString("status", "unknown")))
                    .append(" · 风险：").append(riskLabel(job.optString("riskLevel", "read-only")));
            String createdAt = OperationsTimeFormat.shortTime(job.optString("createdAt", ""));
            if (!createdAt.isEmpty()) {
                text.append("\n创建：").append(createdAt);
            }

            JSONArray timeline = job.optJSONArray("timeline");
            if (timeline != null && timeline.length() > 0) {
                text.append("\n时间线：");
                for (int timelineIndex = 0; timelineIndex < timeline.length(); timelineIndex++) {
                    JSONObject item = timeline.optJSONObject(timelineIndex);
                    if (item == null) {
                        continue;
                    }
                    text.append("\n  ")
                            .append(timelineStageLabel(item.optString("stage", "")))
                            .append("：")
                            .append(timelineStateLabel(item.optString("state", "")));
                    String at = OperationsTimeFormat.shortTime(item.optString("at", ""));
                    if (!at.isEmpty()) {
                        text.append(" · ").append(at);
                    }
                }
            }

            JSONObject evidence = job.optJSONObject("evidence");
            if (evidence != null && evidence.optBoolean("available", false)) {
                text.append("\n证据：")
                        .append(evidenceKindLabel(evidence.optString("kind", "bounded-operation-receipt")))
                        .append(" · ")
                        .append("success".equals(evidence.optString("outcome")) ? "成功" : "失败");
            }
        }
        if (jobs.length() > maximum) {
            text.append("\n\n仅显示最近 12 个作业。");
        }
        text.append("\n\n摘要不含申请设备、理由、输入参数或电脑端内部收据 ID。");
        return text.toString();
    }

    private static String jobStatusLabel(String value) {
        switch (value) {
            case "awaiting_mobile_approval": return "等待手机审批";
            case "awaiting_local_cosign": return "等待电脑端共签";
            case "approved_local": return "等待执行";
            case "approved_mobile": return "手机已批准，等待执行";
            case "executing": return "正在执行";
            case "completed": return "已完成";
            case "failed": return "执行失败";
            case "rejected": return "手机已拒绝";
            case "rejected_local": return "电脑端已拒绝";
            default: return "未知";
        }
    }

    private static String timelineStageLabel(String value) {
        switch (value) {
            case "requested": return "已申请";
            case "mobile_approval": return "手机审批";
            case "local_cosign": return "电脑共签";
            case "execution": return "执行与证据";
            default: return "阶段";
        }
    }

    private static String timelineStateLabel(String value) {
        switch (value) {
            case "completed": return "完成";
            case "approved": return "已批准";
            case "pending": return "等待中";
            case "in_progress": return "执行中";
            case "rejected": return "已拒绝";
            case "failed": return "失败";
            case "not_started": return "未开始";
            case "not_required": return "无需此步骤";
            default: return "未知";
        }
    }

    private static String riskLabel(String value) {
        if ("privileged".equals(value)) {
            return "特权";
        }
        if ("approval-required".equals(value)) {
            return "需审批";
        }
        if ("low-risk".equals(value)) {
            return "低风险";
        }
        return "只读";
    }

    private static String evidenceKindLabel(String value) {
        switch (value) {
            case "service-host-receipt": return "后台服务执行回执";
            case "service-host-error": return "后台服务失败回执";
            case "policy-rejection": return "白名单策略拒绝";
            case "diagnostic-bundle-receipt": return "安全诊断包回执";
            case "window-snapshot-receipt": return "一次性主窗口快照回执";
            case "flow-cancel-request-receipt": return "检测取消请求回执";
            case "message-channel-recovery-receipt": return "消息通道恢复回执";
            default: return "有界运维回执";
        }
    }
}
