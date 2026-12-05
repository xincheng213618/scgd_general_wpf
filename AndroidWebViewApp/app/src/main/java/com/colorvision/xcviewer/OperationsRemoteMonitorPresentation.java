package com.colorvision.xcviewer;

import org.json.JSONObject;

final class OperationsRemoteMonitorPresentation {
    private OperationsRemoteMonitorPresentation() {
    }

    static JSONObject forHost(JSONObject response, String hostId) {
        JSONObject host = response == null ? null : response.optJSONObject("host");
        return host != null && OperationsTargetPolicy.isSameTarget(hostId, host.optString("hostId", ""))
                ? response : null;
    }

    static JSONObject monitor(JSONObject response) {
        JSONObject host = response == null ? null : response.optJSONObject("host");
        JSONObject snapshot = host == null ? null : host.optJSONObject("snapshot");
        return snapshot == null ? null : snapshot.optJSONObject("monitor");
    }

    static String title(String section) {
        switch (section) {
            case "flow": return "远程检测状态";
            case "devices": return "远程设备状态";
            case "message": return "远程消息状态";
            case "alerts": return "远程告警摘要";
            case "performance": return "远程性能快照";
            case "recovery": return "远程恢复状态";
            default: return "远程运行状态";
        }
    }

    static String format(String section, JSONObject monitor) {
        JSONObject payload;
        switch (section) {
            case "flow":
                payload = monitor.optJSONObject("flow");
                return payload == null ? "当前无法读取检测状态。" : OperationsFlowPresentation.summaryText(payload);
            case "devices":
                payload = monitor.optJSONObject("devices");
                return payload == null ? "当前无法读取检测设备汇总。" : DeviceHealthPresentation.summaryText(payload);
            case "message":
                payload = monitor.optJSONObject("messageChannel");
                return (payload == null
                        ? "当前无法读取消息通道状态。"
                        : OperationsMessageChannelPresentation.summaryText(payload))
                        + "\n\n" + formatRemoteMqttService(monitor.optJSONObject("mqttService"));
            case "alerts":
                return formatRemoteAlertSummary(monitor.optJSONObject("alerts"));
            case "performance":
                payload = monitor.optJSONObject("performance");
                return payload == null ? "当前无法读取进程性能快照。" : OperationsPerformancePresentation.summaryText(payload);
            case "recovery":
                return formatRemoteRecoveryStatus(monitor.optJSONObject("applicationRecovery"));
            default:
                return "当前远程状态类别不可用。";
        }
    }

    private static String formatRemoteAlertSummary(JSONObject alerts) {
        if (alerts == null) {
            return "当前无法读取近期告警计数。";
        }
        int count = alerts.optInt("count", 0);
        StringBuilder text = new StringBuilder("近期告警：").append(count).append(" 条")
                .append("\n警告：").append(alerts.optInt("warningCount", 0))
                .append(" · 错误：").append(alerts.optInt("errorCount", 0))
                .append(" · 严重：").append(alerts.optInt("criticalCount", 0));
        String latestAt = OperationsTimeFormat.shortTime(alerts.optString("latestOccurredAt", ""));
        if (!latestAt.isEmpty()) {
            text.append("\n最近发生：").append(latestAt);
        }
        return text.append("\n\n只返回聚合计数和最近发生时间，不包含告警正文、日志、路径或身份信息。")
                .toString();
    }

    private static String formatRemoteRecoveryStatus(JSONObject recovery) {
        if (recovery == null || !recovery.optBoolean("supported", false)) {
            return "当前系统不支持 ColorVision 异常恢复。";
        }
        StringBuilder text = new StringBuilder();
        if (!recovery.optBoolean("registered", false)) {
            text.append("异常恢复尚未就绪。 ");
        } else if (recovery.optBoolean("restartedAfterFailure", false)) {
            text.append("本次启动已由固定目标看门狗或 Windows 异常恢复接管。 ");
        } else if (recovery.optBoolean("automaticWatchdogActive", false)) {
            text.append("本机异常看门狗已就绪，只会恢复同目录 ColorVision。 ");
        } else {
            text.append("Windows 异常恢复已登记。 ");
        }
        return text.append("手机不能指定程序、路径、命令或启动参数。 ").toString();
    }

    private static String formatRemoteMqttService(JSONObject mqttService) {
        if (mqttService == null || !mqttService.optBoolean("available", false)) {
            return "MQTT 固定服务：签名状态暂不可用，远程重启已禁用。";
        }
        String status = mqttService.optString("status", "unknown");
        StringBuilder text = new StringBuilder("MQTT 固定服务：")
                .append(OperationsServiceHealthPresentation.statusLabel(status));
        if (mqttService.optBoolean("maintenanceSupported", false)
                && ("running".equals(status) || "stopped".equals(status)
                || "paused".equals(status))) {
            text.append(" · 可受控重启");
        } else {
            text.append(" · 当前不提供远程重启");
        }
        return text.append("\n该状态独立于 ColorVision 消息连接和订阅状态。 ").toString();
    }
}
