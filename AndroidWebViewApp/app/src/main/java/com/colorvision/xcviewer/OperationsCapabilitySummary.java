package com.colorvision.xcviewer;

import org.json.JSONObject;

/** Text presentation for the read-only capability views and diagnostic summaries. */
final class OperationsCapabilitySummary {
    static final String PATH_APPLICATION = "/ops/v1/snapshot";
    static final String PATH_SERVICE_HEALTH = "/ops/v1/services/health";
    static final String PATH_MESSAGE_CHANNEL = "/ops/v1/messaging/health";
    static final String PATH_RECENT_EVENTS = "/ops/v1/diagnostics/recent-events";
    static final String PATH_FAILURE_EVIDENCE = "/ops/v1/diagnostics/failures";
    static final String PATH_PERFORMANCE = "/ops/v1/diagnostics/performance";
    static final String PATH_AUDIT = "/ops/v1/audit";

    private OperationsCapabilitySummary() {
    }

    static String format(String path, JSONObject response) {
        JSONObject data = response.optJSONObject("data");
        JSONObject payload = data == null ? response : data;
        if ("/ops/v1/alerts".equals(path)) {
            return OperationsRecentEventsPresentation.alertSummaryText(payload);
        }
        if (PATH_RECENT_EVENTS.equals(path)) {
            return OperationsRecentEventsPresentation.summaryText(payload);
        }
        if ("/ops/v1/diagnostics/summary".equals(path)) {
            return OperationsDiagnosticSummary.format(payload);
        }
        if (PATH_FAILURE_EVIDENCE.equals(path)) {
            return formatFailureEvidence(payload);
        }
        if (PATH_PERFORMANCE.equals(path)) {
            return OperationsPerformancePresentation.summaryText(payload);
        }
        if ("/ops/v1/flow/runtime".equals(path)) {
            return OperationsFlowPresentation.summaryText(payload);
        }
        if (PATH_SERVICE_HEALTH.equals(path)) {
            return OperationsServiceHealthPresentation.from(
                    payload, OperationsTimeFormat::shortTime).plainText();
        }
        if ("/ops/v1/devices/health".equals(path)) {
            return DeviceHealthPresentation.summaryText(payload);
        }
        if (PATH_MESSAGE_CHANNEL.equals(path)) {
            return OperationsMessageChannelPresentation.summaryText(payload);
        }
        if (PATH_AUDIT.equals(path)) {
            return OperationsAuditPresentation.from(
                    payload, OperationsTimeFormat::shortTime).plainText();
        }
        if (!PATH_APPLICATION.equals(path)) {
            return pretty(payload);
        }

        JSONObject process = payload.optJSONObject("process");
        JSONObject window = payload.optJSONObject("mainWindow");
        JSONObject secureOperations = payload.optJSONObject("secureOperations");

        String version = payload.optString("version", "未知");
        long uptimeSeconds = payload.optLong("uptimeSeconds", 0);
        double memoryMb = process == null ? 0 : process.optDouble("memoryMb", 0);
        boolean windowExists = window != null && window.optBoolean("exists");
        boolean windowVisible = windowExists && window.optBoolean("isVisible");
        String windowState = window == null ? "未知" : localizeWindowState(window.optString("state", "未知"));
        boolean secureRunning = secureOperations != null && secureOperations.optBoolean("isRunning");
        int pairedDevices = secureOperations == null ? 0 : secureOperations.optInt("pairedDeviceCount", 0);
        boolean relayRunning = secureOperations != null && secureOperations.optBoolean("relayRunning");
        boolean relayConfigured = secureOperations != null && secureOperations.optBoolean("relayConfigured");

        StringBuilder summary = new StringBuilder();
        summary.append("ColorVision ").append(version)
                .append(" · 运行 ").append(OperationsTimeFormat.formatDuration(uptimeSeconds))
                .append(" · 窗口 ").append(windowVisible ? "可见" : windowExists ? "未显示" : "不可用")
                .append('/').append(windowState);
        if (memoryMb > 0) {
            summary.append(" · 内存 ").append(Math.round(memoryMb * 10) / 10.0).append(" MB");
        }
        summary.append("\n后台连接 ").append(secureRunning ? "持续" : "恢复中")
                .append(" · 已配对 ").append(pairedDevices).append(" 台");
        if (relayRunning || relayConfigured) {
            summary.append(" · 中继 ").append(relayRunning ? "运行中" : "未启动");
        }
        return summary.toString();
    }

    static String heading(String path) {
        if ("/ops/v1/alerts".equals(path)) {
            return "当前告警已刷新";
        }
        if (PATH_RECENT_EVENTS.equals(path)) {
            return "近期日志摘要已刷新";
        }
        if ("/ops/v1/diagnostics/summary".equals(path)) {
            return "安全诊断摘要已刷新";
        }
        if (PATH_FAILURE_EVIDENCE.equals(path)) {
            return "崩溃与卡死线索已刷新";
        }
        if (PATH_PERFORMANCE.equals(path)) {
            return "进程性能快照已刷新";
        }
        if ("/ops/v1/flow/runtime".equals(path)) {
            return "当前检测状态已刷新";
        }
        if (PATH_SERVICE_HEALTH.equals(path)) {
            return "白名单服务状态已刷新";
        }
        if ("/ops/v1/devices/health".equals(path)) {
            return "检测设备状态概览已刷新";
        }
        if (PATH_MESSAGE_CHANNEL.equals(path)) {
            return "消息通道健康已刷新";
        }
        if (PATH_AUDIT.equals(path)) {
            return "近期远程操作记录已刷新";
        }
        return "读取成功 · " + path;
    }

    private static String formatFailureEvidence(JSONObject payload) {
        OperationsFailureEvidence.Snapshot snapshot =
                OperationsFailureEvidence.fromLocalPayload(payload);
        return OperationsFailureEvidence.format(
                snapshot, OperationsTimeFormat.shortTime(snapshot.latestEvidenceAt));
    }

    private static String localizeWindowState(String value) {
        if ("Normal".equalsIgnoreCase(value)) {
            return "正常";
        }
        if ("Minimized".equalsIgnoreCase(value)) {
            return "已最小化";
        }
        if ("Maximized".equalsIgnoreCase(value)) {
            return "已最大化";
        }
        return value;
    }

    static String pretty(JSONObject value) {
        try {
            return value.toString(2);
        } catch (Exception ignored) {
            return value.toString();
        }
    }
}
