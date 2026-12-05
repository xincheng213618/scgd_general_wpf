package com.colorvision.xcviewer;

import org.json.JSONObject;

final class OperationsDiagnosticSummary {
    private OperationsDiagnosticSummary() {
    }

    static String format(JSONObject payload) {
        long workingSetBytes = payload.optLong("processWorkingSetBytes", 0L);
        StringBuilder text = new StringBuilder();
        text.append("应用：").append(payload.optString("application", "ColorVision"))
                .append(' ').append(payload.optString("applicationVersion", "未知"))
                .append("\n操作系统：").append(payload.optString("os", "未知"))
                .append("\n进程架构：").append(payload.optString("processArchitecture", "未知"))
                .append("\n运行时：").append(payload.optString("runtime", "未知"));
        if (workingSetBytes > 0) {
            text.append("\n进程内存：").append(Math.round(workingSetBytes / 1024d / 1024d * 10) / 10.0).append(" MB");
        }
        text.append("\n生成时间：").append(OperationsTimeFormat.shortTime(payload.optString("generatedAt", "")))
                .append("\n\n摘要不包含机器名、用户名、设备 ID、证书指纹或网络地址。");
        return text.toString();
    }

    static String shareText(
            JSONObject connection,
            JSONObject events,
            JSONObject services,
            JSONObject performance,
            JSONObject flowRuntime,
            JSONObject devices,
            JSONObject messageChannel) {
        JSONObject desktop = connection.optJSONObject("desktop");
        String window = desktop == null ? "未知" : desktop.optString("windowState", "未知")
                + (desktop.optBoolean("isVisible", false) ? "（可见）" : "（不可见）");
        return "ColorVision 安全诊断摘要"
                + "\n电脑版本：" + connection.optString("applicationVersion", "未知")
                + "\n运行时：" + connection.optString("runtime", "未知")
                + "\n桌面主窗口：" + window
                + "\n可用能力：" + connection.optInt("availableCapabilityCount", 0)
                + "\n待处理作业：" + connection.optInt("pendingJobCount", 0)
                + "\n\n当前检测状态"
                + "\n" + OperationsFlowPresentation.summaryText(flowRuntime)
                + "\n\n进程性能快照"
                + "\n" + OperationsPerformancePresentation.summaryText(performance)
                + "\n\n消息通道健康"
                + "\n" + OperationsMessageChannelPresentation.summaryText(messageChannel)
                + "\n\n检测设备状态"
                + "\n" + DeviceHealthPresentation.summaryText(devices)
                + "\n\n" + OperationsServiceHealthPresentation.from(services, OperationsTimeFormat::shortTime).plainText()
                + "\n\n" + OperationsRecentEventsPresentation.summaryText(events)
                + "\n\n该文本不包含设备密钥、证书指纹、设备 ID、检测设备身份、用户名、机器名、地址、端口、端点、Topic、消息载荷、配置、凭据、原始设备状态或完整日志。";
    }
}
