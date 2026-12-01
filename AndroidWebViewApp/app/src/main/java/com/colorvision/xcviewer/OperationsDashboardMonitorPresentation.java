package com.colorvision.xcviewer;

import org.json.JSONObject;

import java.util.EnumMap;
import java.util.Map;

import com.colorvision.xcviewer.OperationsDashboardStatusFormatter.Row;

final class OperationsDashboardMonitorPresentation {
    final Map<Row, OperationsDashboardStatusFormatter.Item> items;
    final boolean flowCanCancel;

    private OperationsDashboardMonitorPresentation(
            Map<Row, OperationsDashboardStatusFormatter.Item> items,
            boolean flowCanCancel) {
        this.items = items;
        this.flowCanCancel = flowCanCancel;
    }

    static OperationsDashboardMonitorPresentation from(JSONObject monitor) {
        JSONObject flow = monitor.optJSONObject("flow");
        JSONObject devices = monitor.optJSONObject("devices");
        JSONObject messages = monitor.optJSONObject("messageChannel");
        JSONObject alerts = monitor.optJSONObject("alerts");
        JSONObject performance = monitor.optJSONObject("performance");
        JSONObject mainUi = performance == null ? null : performance.optJSONObject("mainUi");
        JSONObject recovery = monitor.optJSONObject("applicationRecovery");

        boolean flowAvailable = flow != null && flow.optBoolean("available", false);
        boolean flowActive = flow != null && flow.optBoolean("isActive", false);
        boolean flowCanCancel = flowAvailable && flowActive && flow.optBoolean("cancelAvailable", false);
        Map<Row, OperationsDashboardStatusFormatter.Item> items = new EnumMap<>(Row.class);
        items.put(Row.FLOW, OperationsDashboardStatusFormatter.flow(
                flowAvailable, flowActive, flow == null ? "idle" : flow.optString("phase", "idle")));
        items.put(Row.DEVICES, OperationsDashboardStatusFormatter.devices(
                devices != null && devices.optBoolean("available", false),
                devices != null && devices.optBoolean("hasConfiguredDevices", false),
                devices == null ? 0 : devices.optInt("readyCount", 0),
                devices == null ? 0 : devices.optInt("busyCount", 0),
                devices == null ? 0 : devices.optInt("attentionCount", 0),
                devices == null ? 0 : devices.optInt("totalCount", 0),
                DeviceHealthPresentation.from(devices).compactAttentionSummary()));
        items.put(Row.MESSAGES, OperationsDashboardStatusFormatter.messageChannel(
                messages != null && messages.optBoolean("available", false),
                messages != null && messages.optBoolean("connected", false),
                messages != null && messages.optBoolean("subscriptionReady", false),
                messages == null ? 0 : messages.optInt("activeSubscriptionCount", 0),
                messages == null ? 0 : messages.optInt("registeredSubscriptionCount", 0)));
        items.put(Row.ALERTS, OperationsDashboardStatusFormatter.alerts(
                alerts != null,
                alerts == null ? 0 : alerts.optInt("warningCount", 0),
                alerts == null ? 0 : alerts.optInt("errorCount", 0),
                alerts == null ? 0 : alerts.optInt("criticalCount", 0),
                alerts == null ? "" : alerts.optString("primarySource", "")));
        items.put(Row.PERFORMANCE, OperationsDashboardStatusFormatter.performance(
                performance != null,
                performance == null ? 0 : performance.optDouble("cpuPercent", 0),
                mainUi == null ? "unavailable" : mainUi.optString("state", "unavailable")));
        items.put(Row.RECOVERY, OperationsDashboardStatusFormatter.recovery(
                recovery != null,
                recovery != null && recovery.optBoolean("supported", false),
                recovery != null && recovery.optBoolean("registered", false),
                recovery != null && recovery.optBoolean("automaticWatchdogActive", false)));
        return new OperationsDashboardMonitorPresentation(items, flowCanCancel);
    }

    static OperationsDashboardMonitorPresentation unavailable() {
        Map<Row, OperationsDashboardStatusFormatter.Item> items = new EnumMap<>(Row.class);
        items.put(Row.FLOW, OperationsDashboardStatusFormatter.flow(false, false, "idle"));
        items.put(Row.DEVICES, OperationsDashboardStatusFormatter.devices(false, false, 0, 0, 0, 0, ""));
        items.put(Row.MESSAGES, OperationsDashboardStatusFormatter.messageChannel(false, false, false, 0, 0));
        items.put(Row.ALERTS, OperationsDashboardStatusFormatter.unavailable("告警"));
        items.put(Row.PERFORMANCE, OperationsDashboardStatusFormatter.performance(false, 0, "unavailable"));
        items.put(Row.RECOVERY, OperationsDashboardStatusFormatter.unavailable("恢复"));
        return new OperationsDashboardMonitorPresentation(items, false);
    }

    static OperationsDashboardStatusFormatter.Item application(JSONObject response) {
        JSONObject data = response.optJSONObject("data");
        JSONObject payload = data == null ? response : data;
        JSONObject process = payload.optJSONObject("process");
        JSONObject window = payload.optJSONObject("mainWindow");
        return OperationsDashboardStatusFormatter.application(
                true,
                payload.optString("version", "未知"),
                window != null && window.optBoolean("exists"),
                window != null && window.optBoolean("isVisible"),
                window == null ? "" : window.optString("state", ""),
                process == null ? 0 : process.optDouble("memoryMb", 0));
    }
}
