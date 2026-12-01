package com.colorvision.xcviewer;

import org.json.JSONObject;

import java.text.SimpleDateFormat;
import java.util.ArrayList;
import java.util.Collections;
import java.util.Date;
import java.util.List;
import java.util.Locale;

final class OperationsLiveMonitorPresentation {
    static final String SHARE_SUBJECT = "ColorVision 远程观察趋势";
    private static final int DEFAULT_REFRESH_SECONDS = 10;

    private OperationsLiveMonitorPresentation() {
    }

    static ViewModel from(
            JSONObject snapshot,
            OperationsLiveMonitorTrend.Summary trend,
            boolean autoRefresh,
            String capturedAtLabel) {
        OperationsLiveMonitorTrend.Summary currentTrend = trend == null
                ? OperationsLiveMonitorTrend.Summary.empty() : trend;
        int refreshSeconds = snapshot == null
                ? DEFAULT_REFRESH_SECONDS
                : Math.max(1, Math.min(300,
                        snapshot.optInt("suggestedRefreshSeconds", DEFAULT_REFRESH_SECONDS)));
        String refreshMode = autoRefresh
                ? "自动观察每 " + refreshSeconds + " 秒"
                : "自动观察已暂停";
        String captured = capturedAtLabel == null || capturedAtLabel.trim().isEmpty()
                ? "最近采集时间未知" : "最近采集 " + capturedAtLabel.trim();
        String overview = refreshMode
                + " · 本次样本 " + currentTrend.sampleCount + "/"
                + OperationsLiveMonitorTrend.MAX_SAMPLES
                + "\n" + captured + " · 后台守护每 60 秒";

        List<OperationsDashboardStatusFormatter.Item> statuses = new ArrayList<>();
        JSONObject flow = child(snapshot, "flow");
        statuses.add(OperationsDashboardStatusFormatter.flow(
                flow != null && flow.optBoolean("available", false),
                flow != null && flow.optBoolean("isActive", false),
                flow == null ? "unavailable" : flow.optString("phase", "unavailable")));

        JSONObject devices = child(snapshot, "devices");
        DeviceHealthPresentation.ViewModel deviceHealth =
                DeviceHealthPresentation.from(devices);
        statuses.add(OperationsDashboardStatusFormatter.devices(
                devices != null && devices.optBoolean("available", false),
                devices != null && devices.optBoolean("hasConfiguredDevices", false),
                count(devices, "readyCount"),
                count(devices, "busyCount"),
                count(devices, "attentionCount"),
                count(devices, "totalCount"),
                deviceHealth.compactAttentionSummary()));

        JSONObject message = child(snapshot, "messageChannel");
        statuses.add(OperationsDashboardStatusFormatter.messageChannel(
                message != null && message.optBoolean("available", false),
                message != null && message.optBoolean("connected", false),
                message != null && message.optBoolean("subscriptionReady", false),
                count(message, "activeSubscriptionCount"),
                count(message, "registeredSubscriptionCount")));

        JSONObject performance = child(snapshot, "performance");
        JSONObject mainUi = child(performance, "mainUi");
        statuses.add(OperationsDashboardStatusFormatter.performance(
                performance != null,
                performance == null ? 0 : performance.optDouble("cpuPercent", 0),
                mainUi == null ? "unavailable"
                        : mainUi.optString("state", "unavailable")));

        JSONObject alerts = child(snapshot, "alerts");
        statuses.add(OperationsDashboardStatusFormatter.alerts(
                alerts != null,
                count(alerts, "warningCount"),
                count(alerts, "errorCount"),
                count(alerts, "criticalCount"),
                alerts == null ? "" : alerts.optString("primarySource", "")));

        JSONObject recovery = child(snapshot, "applicationRecovery");
        statuses.add(OperationsDashboardStatusFormatter.recovery(
                recovery != null,
                recovery != null && recovery.optBoolean("supported", false),
                recovery != null && recovery.optBoolean("registered", false),
                recovery != null && recovery.optBoolean("automaticWatchdogActive", false)));

        return new ViewModel(
                overview,
                "当前电脑的脱敏聚合快照；异常状态会明确标为需关注。",
                Collections.unmodifiableList(statuses),
                trendSummary(currentTrend),
                currentTrend.sampleCount < 2
                        ? OperationsDashboardStatusFormatter.TONE_MUTED
                        : trendTone(currentTrend),
                "仅在手机内存保留最近 30 个脱敏样本，离开本页即清空；服务器不保存采样历史。");
    }

    private static JSONObject child(JSONObject parent, String name) {
        return parent == null ? null : parent.optJSONObject(name);
    }

    private static int count(JSONObject value, String name) {
        return value == null ? 0 : Math.max(0, value.optInt(name, 0));
    }

    static int attentionAlertCount(JSONObject alerts) {
        return count(alerts, "warningCount")
                + count(alerts, "errorCount")
                + count(alerts, "criticalCount");
    }

    private static String trendSummary(OperationsLiveMonitorTrend.Summary summary) {
        if (summary.sampleCount < 2) {
            String recovery = deviceRecoverySummary(summary);
            if (!recovery.isEmpty()) {
                return recovery;
            }
            return "再采集 1 个样本后显示本次趋势";
        }
        String latency = summary.maximumUiLatencyMilliseconds == null
                ? "界面延迟未知"
                : "界面最大延迟 " + summary.maximumUiLatencyMilliseconds + " ms";
        String base = String.format(
                Locale.CHINA,
                "%d 个样本 · %s–%s · %s\n"
                        + "CPU 平均 %.1f%% / 峰值 %.1f%%\n"
                        + "工作集 %.1f–%.1f MB · %s\n"
                        + "界面偏慢 %d 次 · 超时 %d 次\n"
                        + "检测阶段 %s · 切换 %d 次 · 告警最高 %d",
                summary.sampleCount,
                clock(summary.startedAtMilliseconds),
                clock(summary.endedAtMilliseconds),
                elapsed(summary.endedAtMilliseconds - summary.startedAtMilliseconds),
                summary.averageCpuPercent,
                summary.maximumCpuPercent,
                summary.minimumWorkingSetMb,
                summary.maximumWorkingSetMb,
                latency,
                summary.slowUiSampleCount,
                summary.unresponsiveUiSampleCount,
                flowPhase(summary.latestFlowPhase),
                summary.flowPhaseTransitionCount,
                summary.maximumAlertCount);
        String recovery = deviceRecoverySummary(summary);
        return recovery.isEmpty() ? base : base + "\n" + recovery;
    }

    static String deviceRecoverySummary(OperationsLiveMonitorTrend.Summary summary) {
        if (summary == null || !summary.deviceRecoveryTracked) {
            return "";
        }
        if (!summary.latestDeviceHealthAvailable) {
            return "设备恢复暂无法确认 · 当前状态不可用";
        }
        if (summary.latestDeviceAttentionCount > 0) {
            return "设备恢复待确认 · 当前仍有 "
                    + summary.latestDeviceAttentionCount + " 台需关注";
        }
        if (summary.deviceRecoveryConfirmed()) {
            return "设备恢复已确认 · 连续 "
                    + summary.consecutiveHealthyDeviceSamples
                    + " 个样本正常（开始需关注 "
                    + summary.initialDeviceAttentionCount + " 台）";
        }
        return "设备状态暂时正常 · 再采集 1 个正常样本后确认恢复";
    }

    private static String clock(long milliseconds) {
        if (milliseconds <= 0) {
            return "时间未知";
        }
        return new SimpleDateFormat("HH:mm:ss", Locale.CHINA).format(new Date(milliseconds));
    }

    private static String elapsed(long milliseconds) {
        long seconds = Math.max(0, milliseconds) / 1_000;
        long minutes = seconds / 60;
        long remainder = seconds % 60;
        return minutes > 0 ? minutes + " 分 " + remainder + " 秒" : remainder + " 秒";
    }

    private static String flowPhase(String value) {
        if ("preparing".equals(value)) {
            return "准备中";
        }
        if ("running".equals(value)) {
            return "执行中";
        }
        if ("finalizing".equals(value)) {
            return "收尾中";
        }
        if ("idle".equals(value)) {
            return "空闲";
        }
        return "未知";
    }

    private static int trendTone(OperationsLiveMonitorTrend.Summary summary) {
        return summary.unresponsiveUiSampleCount > 0
                || summary.slowUiSampleCount > 0
                || summary.maximumAlertCount > 0
                ? OperationsDashboardStatusFormatter.TONE_ATTENTION
                : OperationsDashboardStatusFormatter.TONE_DEFAULT;
    }

    static OperationsLiveMonitorTrend.Sample sampleFromSnapshot(long capturedAtMilliseconds, JSONObject snapshot) {
        JSONObject flow = snapshot.optJSONObject("flow");
        JSONObject performance = snapshot.optJSONObject("performance");
        JSONObject mainUi = performance == null ? null : performance.optJSONObject("mainUi");
        JSONObject alerts = snapshot.optJSONObject("alerts");
        JSONObject devices = snapshot.optJSONObject("devices");
        Long uiLatency = mainUi != null
                && mainUi.has("latencyMilliseconds")
                && !mainUi.isNull("latencyMilliseconds")
                ? mainUi.optLong("latencyMilliseconds", 0)
                : null;
        return new OperationsLiveMonitorTrend.Sample(
                capturedAtMilliseconds,
                performance == null ? 0 : performance.optDouble("cpuPercent", 0),
                performance == null ? 0 : performance.optDouble("workingSetMb", 0),
                mainUi == null ? "unavailable" : mainUi.optString("state", "unavailable"),
                uiLatency,
                flow == null ? "unavailable" : flow.optString("phase", "unavailable"),
                attentionAlertCount(alerts),
                devices != null && devices.optBoolean("available", false),
                devices == null ? 0 : devices.optInt("attentionCount", 0));
    }

    static String latestState(JSONObject snapshot, OperationsLiveMonitorTrend.Summary trend) {
        JSONObject flow = snapshot.optJSONObject("flow");
        JSONObject performance = snapshot.optJSONObject("performance");
        JSONObject mainUi = performance == null ? null : performance.optJSONObject("mainUi");
        JSONObject alerts = snapshot.optJSONObject("alerts");
        JSONObject devices = snapshot.optJSONObject("devices");
        JSONObject messageChannel = snapshot.optJSONObject("messageChannel");
        String uiState = mainUi == null ? "unavailable" : mainUi.optString("state", "unavailable");
        int criticalCount = alerts == null ? 0 : alerts.optInt("criticalCount", 0);
        int errorCount = alerts == null ? 0 : alerts.optInt("errorCount", 0);
        boolean flowActive = flow != null && flow.optBoolean("isActive", false);

        String prefix;
        int deviceAttentionCount = devices == null || !devices.optBoolean("available", false)
                ? 0 : devices.optInt("attentionCount", 0);
        boolean messageChannelAttention = messageChannel != null
                && messageChannel.optBoolean("available", false)
                && messageChannel.optBoolean("attentionRequired", false);
        if ("unresponsive".equals(uiState)) {
            prefix = "主界面响应超时";
        } else if (criticalCount > 0) {
            prefix = "发现严重告警";
        } else if (messageChannelAttention) {
            prefix = "消息通道状态需要关注";
        } else if (trend.deviceRecoveryConfirmed()) {
            prefix = "检测设备恢复已确认";
        } else if (trend.deviceRecoveryPendingConfirmation()) {
            prefix = "检测设备状态已正常 · 正在复核";
        } else if (trend.deviceRecoveryTracked && !trend.latestDeviceHealthAvailable) {
            prefix = "检测设备恢复暂无法确认";
        } else if (deviceAttentionCount > 0) {
            prefix = "检测设备状态需要关注";
        } else if (errorCount > 0) {
            prefix = "发现错误事件";
        } else if ("slow".equals(uiState)) {
            prefix = "主界面响应偏慢";
        } else if (flowActive) {
            prefix = "检测活动正在进行";
        } else {
            prefix = "当前聚合状态稳定";
        }
        return prefix;
    }

    static String shareReport(
            JSONObject snapshot, OperationsLiveMonitorTrend.Summary summary) {
        return SHARE_SUBJECT
                + formatLiveMonitorTrend(summary)
                + formatLiveMonitorShareContext(snapshot)
                + "\n\n该文本只包含本次手机内存中的聚合趋势和当前脱敏运行汇总，不含流程、模板、批次、节点、参数、结果、进程身份、主机、用户、端点、设备身份、Topic、消息载荷、配置、凭据、原始设备状态、日志正文或检测数据。";
    }

    private static String formatLiveMonitorTrend(OperationsLiveMonitorTrend.Summary summary) {
        if (summary.sampleCount < 2) {
            return "\n\n本次趋势：再采集 1 个样本后显示。";
        }

        StringBuilder text = new StringBuilder();
        text.append("\n\n本次内存趋势：").append(summary.sampleCount)
                .append(" / ").append(OperationsLiveMonitorTrend.MAX_SAMPLES).append(" 个样本")
                .append(" · ").append(OperationsTimeFormat.clockTime(summary.startedAtMilliseconds))
                .append(" 至 ").append(OperationsTimeFormat.clockTime(summary.endedAtMilliseconds))
                .append(" · ").append(OperationsFlowPresentation.formatElapsedMilliseconds(
                        summary.endedAtMilliseconds - summary.startedAtMilliseconds))
                .append("\nCPU：均值 ").append(OperationsPerformancePresentation.roundOne(summary.averageCpuPercent))
                .append("% · 峰值 ").append(OperationsPerformancePresentation.roundOne(summary.maximumCpuPercent)).append('%')
                .append("\n工作集：").append(OperationsPerformancePresentation.roundOne(summary.minimumWorkingSetMb))
                .append(" 至 ").append(OperationsPerformancePresentation.roundOne(summary.maximumWorkingSetMb)).append(" MB")
                .append("\n主界面：最大延迟 ")
                .append(summary.maximumUiLatencyMilliseconds == null
                        ? "不可用" : summary.maximumUiLatencyMilliseconds + " ms")
                .append(" · 慢 ").append(summary.slowUiSampleCount)
                .append(" 次 · 超时 ").append(summary.unresponsiveUiSampleCount).append(" 次")
                .append("\n检测阶段：").append(OperationsFlowPresentation.flowPhaseLabel(summary.latestFlowPhase))
                .append(" · 切换 ").append(summary.flowPhaseTransitionCount).append(" 次")
                .append("\n告警计数：当前 ").append(summary.latestAlertCount)
                .append(" · 本次最高 ").append(summary.maximumAlertCount);
        String deviceRecovery = deviceRecoverySummary(summary);
        if (!deviceRecovery.isEmpty()) {
            text.append("\n").append(deviceRecovery);
        }
        return text.toString();
    }

    private static String formatLiveMonitorShareContext(JSONObject snapshot) {
        if (snapshot == null) {
            return "";
        }

        StringBuilder text = new StringBuilder();
        JSONObject messageChannel = snapshot.optJSONObject("messageChannel");
        if (messageChannel != null && messageChannel.optBoolean("available", false)) {
            text.append("\n\n消息通道：")
                    .append(OperationsMessageChannelPresentation.summaryStateLabel(messageChannel.optString("state", "unavailable")))
                    .append(" · 订阅 ")
                    .append(messageChannel.optInt("activeSubscriptionCount", 0))
                    .append('/')
                    .append(messageChannel.optInt("registeredSubscriptionCount", 0));
        }

        JSONObject devices = snapshot.optJSONObject("devices");
        if (devices != null && devices.optBoolean("available", false)
                && devices.optBoolean("hasConfiguredDevices", false)) {
            text.append("\n检测设备：共 ").append(devices.optInt("totalCount", 0)).append(" 台 · ");
            DeviceHealthPresentation.appendDeviceStateCounts(text, devices);
            DeviceHealthPresentation.appendDeviceUnavailableReasons(text, devices);
        }
        return text.toString();
    }

    static final class ViewModel {
        final String overview;
        final String statusCaption;
        final List<OperationsDashboardStatusFormatter.Item> statuses;
        final String trendSummary;
        final int trendTone;
        final String privacyNote;

        ViewModel(
                String overview,
                String statusCaption,
                List<OperationsDashboardStatusFormatter.Item> statuses,
                String trendSummary,
                int trendTone,
                String privacyNote) {
            this.overview = overview;
            this.statusCaption = statusCaption;
            this.statuses = statuses;
            this.trendSummary = trendSummary;
            this.trendTone = trendTone;
            this.privacyNote = privacyNote;
        }
    }
}
