package com.colorvision.xcviewer;

import org.json.JSONObject;

final class OperationsFlowPresentation {
    private OperationsFlowPresentation() {
    }

    static String summaryText(JSONObject payload) {
        if (!payload.optBoolean("available", false)) {
            return "流程运行时尚未就绪。\n\n这通常表示流程界面尚未初始化或电脑主界面暂时无响应；不会因此自动执行或停止任何检测。";
        }

        String phase = payload.optString("phase", "idle");
        StringBuilder text = new StringBuilder();
        text.append("当前阶段：").append(flowPhaseLabel(phase))
                .append("\n流程配置：")
                .append(payload.optBoolean("hasConfiguredFlow", false) ? "电脑端已有可用流程" : "电脑端尚未加载可用流程")
                .append("\n远程取消：")
                .append(payload.optBoolean("cancelAvailable", false)
                        ? "当前主检测可在持续观察页确认取消"
                        : "当前不可用");
        if (payload.optBoolean("progressAvailable", false)
                && payload.has("progressPercent")
                && !payload.isNull("progressPercent")) {
            text.append("\n进度：")
                    .append(OperationsPerformancePresentation.roundOne(
                            payload.optDouble("progressPercent", 0)))
                    .append('%');
            if (payload.optBoolean("progressIsHistoricalEstimate", false)) {
                text.append("（按历史耗时估算）");
            }
        }
        if (payload.has("elapsedMilliseconds") && !payload.isNull("elapsedMilliseconds")) {
            text.append("\n本次已用时：")
                    .append(formatElapsedMilliseconds(payload.optLong("elapsedMilliseconds", 0)));
        }

        String lastStatus = payload.optString("lastRunStatus", "none");
        if (!"none".equals(lastStatus)) {
            text.append("\n最近一次结果：").append(flowOutcomeLabel(lastStatus));
            if (payload.has("lastRunDurationMilliseconds")
                    && !payload.isNull("lastRunDurationMilliseconds")) {
                text.append(" · ")
                        .append(formatElapsedMilliseconds(payload.optLong("lastRunDurationMilliseconds", 0)));
            }
        }
        text.append("\n观测时间：").append(OperationsTimeFormat.shortTime(payload.optString("observedAt", "")))
                .append("\n\n状态内容只读。进度来自历史耗时估算，长时间不变化不能单独证明流程卡住；可结合进程性能、主界面响应和近期日志判断。取消动作只在持续观察页经明确确认后执行。")
                .append("\n\n摘要不含流程名、模板 ID、批次号、节点名、参数、结果文本或检测数据。");
        return text.toString();
    }

    static String flowPhaseLabel(String value) {
        switch (value) {
            case "preparing": return "正在准备检测";
            case "running": return "检测执行中";
            case "finalizing": return "检测已结束，正在收尾";
            case "idle": return "当前未在检测";
            default: return "暂不可用";
        }
    }

    private static String flowOutcomeLabel(String value) {
        switch (value) {
            case "completed": return "已完成";
            case "failed": return "失败";
            case "canceled": return "已取消";
            case "timed_out": return "超时";
            default: return "暂无";
        }
    }

    static String formatElapsedMilliseconds(long milliseconds) {
        long totalSeconds = Math.max(0, milliseconds) / 1000;
        long hours = totalSeconds / 3600;
        long minutes = (totalSeconds % 3600) / 60;
        long seconds = totalSeconds % 60;
        if (hours > 0) {
            return hours + " 小时 " + minutes + " 分 " + seconds + " 秒";
        }
        if (minutes > 0) {
            return minutes + " 分 " + seconds + " 秒";
        }
        return seconds + " 秒";
    }
}
