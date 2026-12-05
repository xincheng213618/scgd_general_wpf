package com.colorvision.xcviewer;

import android.os.Handler;
import android.os.Looper;
import android.view.View;
import android.widget.Button;

import org.json.JSONObject;

import java.util.Map;
import java.util.concurrent.Executor;

import static com.colorvision.xcviewer.OperationsCapabilitySummary.PATH_APPLICATION;
import static com.colorvision.xcviewer.OperationsDashboardStatusFormatter.Row;

final class OperationsDashboardController {
    private final AppPreferences preferences;
    private final OperationsActivityLayout layout;
    private final OperationsDashboardUi ui;
    private final OperationsDashboardStatusView statusRows;
    private final OperationsMonitorAlertSource alertSource;
    private final ThemeManager theme;
    private final Executor reads;
    private final Host host;
    private final Handler main = new Handler(Looper.getMainLooper());
    private Button priority;
    private int generation;
    private boolean relay;
    private boolean remoteFresh;
    private boolean summaryLoaded;
    private boolean flowCanCancel;
    private String lastUpdateClock = "";

    OperationsDashboardController(AppPreferences preferences, OperationsActivityLayout layout,
            OperationsDashboardUi ui, OperationsMonitorAlertSource alertSource, ThemeManager theme,
            Executor reads, Host host) {
        this.preferences = preferences;
        this.layout = layout;
        this.ui = ui;
        this.alertSource = alertSource;
        this.theme = theme;
        this.reads = reads;
        this.host = host;
        statusRows = new OperationsDashboardStatusView(layout.actions.getContext(), theme, layout.actions, ui);
    }

    void showDirect() {
        begin(false);
        remoteFresh = true;
        showChannelState(false);
        layout.details.setText(R.string.operations_dashboard_loading_summary);
        showFreshness(OperationsDashboardFreshness.loading());
        addPriority();
        statusRows.build(false, true, host::openStatusRow);
    }

    void showRelay(JSONObject response) {
        begin(true);
        remoteFresh = new OperationsRemoteCapabilityPolicy(response, System.currentTimeMillis()).fresh;
        addPriority();
        if (OperationsRemoteMonitorPresentation.monitor(response) != null) {
            statusRows.build(true, remoteFresh, host::openStatusRow);
        }
        updateRelay(response);
    }

    private void begin(boolean relay) {
        resetSurface();
        this.relay = relay;
        layout.progress.setVisibility(View.GONE);
        layout.title.setTitle("运维伴侣");
        ui.clear();
    }

    void updateRelay(JSONObject response) {
        JSONObject signedHost = response.optJSONObject("host");
        if (signedHost == null) {
            layout.state.setText("远程中继响应不完整");
            layout.details.setText("配对资料已保留，可稍后重试。");
            markUnavailable("中继响应不完整");
            return;
        }
        long signedAt = signedHost.optLong("signedAt", 0L);
        long now = System.currentTimeMillis();
        remoteFresh = OperationsRelayPolicy.isHostFresh(signedAt, now);
        JSONObject snapshot = signedHost.optJSONObject("snapshot");
        JSONObject monitor = OperationsRemoteMonitorPresentation.monitor(response);
        JSONObject window = snapshot == null ? null : snapshot.optJSONObject("mainWindow");
        showChannelState(true);
        statusRows.updateChannel(true, remoteFresh);
        if (monitor == null) {
            markUnavailable("实时摘要不可用");
        } else {
            renderMonitor(monitor);
            markUpdated(signedAt * 1_000L);
        }
        setPriority(remoteFresh ? OperationsDashboardAdvisor.fromMonitor(monitor, host.remindersAvailable())
                : OperationsDashboardAdvisor.staleRemoteSnapshot());
        layout.details.setText(OperationsDashboardOverview.remoteSummary(remoteFresh,
                snapshot != null && snapshot.optBoolean("isRunning", false),
                window != null && window.optBoolean("exists", false),
                window != null && window.optBoolean("isVisible", false),
                monitor != null, signedAt, now));
    }

    void showChannelState(boolean relay) {
        layout.state.setText(host.connectionLabel(relay, remoteFresh));
    }

    void showVerifiedApplication(JSONObject response) {
        updateApplication(response);
        layout.details.setText(OperationsCapabilitySummary.format(PATH_APPLICATION, response));
    }

    void updateApplication(JSONObject response) {
        if (response != null && statusRows.has(Row.APPLICATION)) {
            statusRows.update(Row.APPLICATION, OperationsDashboardMonitorPresentation.application(response));
            statusRows.sort(relay, remoteFresh);
        }
    }

    void applicationUnavailable() {
        statusRows.update(Row.APPLICATION, OperationsDashboardStatusFormatter.unavailable("应用"));
        statusRows.sort(relay, remoteFresh);
    }

    void readDirectMonitor() {
        int capturedGeneration = generation;
        OperationsForegroundConnectionController.Binding binding = host.binding();
        if (binding == null) {
            return;
        }
        reads.execute(() -> {
            try {
                JSONObject monitor = binding.direct.get("/ops/v1/monitor").optJSONObject("data");
                if (monitor != null) {
                    alertSource.enrich(monitor, true, binding.direct);
                }
                main.post(() -> {
                    if (ownsDirectRead(capturedGeneration, binding.direct)) {
                        updateDirectMonitor(monitor);
                    }
                });
            } catch (Exception failure) {
                main.post(() -> {
                    if (ownsDirectRead(capturedGeneration, binding.direct)) {
                        markUnavailable("实时摘要读取失败");
                    }
                });
            }
        });
    }

    void updateDirectMonitor(JSONObject snapshot) {
        if (snapshot == null) {
            markUnavailable("实时摘要不可用");
            return;
        }
        renderMonitor(snapshot);
        markUpdated(System.currentTimeMillis());
    }

    boolean ownsDirectRead(int readGeneration, OperationsApiClient direct) {
        OperationsForegroundConnectionController.Binding active = host.binding();
        return readGeneration == generation && active != null && direct == active.direct
                && host.isVisible(false) && preferences.isActiveOperationsPairing(active.hostId, active.revision);
    }

    private void renderMonitor(JSONObject monitor) {
        if (!statusRows.has(Row.FLOW)) {
            return;
        }
        OperationsForegroundConnectionController.Binding binding = host.binding();
        alertSource.enrich(monitor, false, binding == null ? null : binding.direct);
        summaryLoaded = true;
        host.onMonitor(monitor, relay, remoteFresh);
        OperationsDashboardMonitorPresentation model = OperationsDashboardMonitorPresentation.from(monitor);
        flowCanCancel = !relay && model.flowCanCancel;
        applyRows(model);
        setPriority(relay && !remoteFresh ? OperationsDashboardAdvisor.staleRemoteSnapshot()
                : OperationsDashboardAdvisor.fromMonitor(monitor, host.remindersAvailable()));
    }

    private void applyRows(OperationsDashboardMonitorPresentation model) {
        for (Map.Entry<Row, OperationsDashboardStatusFormatter.Item> row : model.items.entrySet()) {
            statusRows.update(row.getKey(), row.getValue());
        }
        statusRows.sort(relay, remoteFresh);
    }

    private void markUpdated(long timestamp) {
        String clock = OperationsTimeFormat.clockTime(timestamp);
        if (!relay || remoteFresh) {
            lastUpdateClock = clock;
        }
        showFreshness(OperationsDashboardFreshness.updated(clock, relay, remoteFresh));
    }

    private void markUnavailable(String reason) {
        if (!summaryLoaded && statusRows.has(Row.FLOW)) {
            flowCanCancel = false;
            applyRows(OperationsDashboardMonitorPresentation.unavailable());
            setPriority(relay && !remoteFresh ? OperationsDashboardAdvisor.staleRemoteSnapshot()
                    : OperationsDashboardAdvisor.unavailable());
        }
        showFreshness(OperationsDashboardFreshness.unavailable(reason, lastUpdateClock));
    }

    private void showFreshness(OperationsDashboardFreshness.Presentation presentation) {
        layout.dashboardFreshness.setText(presentation.label);
        layout.dashboardFreshness.setTextColor(presentation.tone == OperationsDashboardFreshness.TONE_ATTENTION
                ? theme.errorColor() : theme.onPrimaryContainerColor());
        layout.dashboardFreshness.setAlpha(presentation.tone == OperationsDashboardFreshness.TONE_MUTED ? 0.72f : 1f);
        layout.dashboardFreshness.setVisibility(host.isVisible(relay) ? View.VISIBLE : View.GONE);
    }

    private void addPriority() {
        ui.addDashboardSection("建议操作");
        priority = ui.dashboardPrimaryButton("正在分析运行状态…", null);
        priority.setEnabled(false);
        ui.addDashboardWideAction(priority);
    }

    private void setPriority(OperationsDashboardAdvisor.Recommendation recommendation) {
        if (priority != null && recommendation != null) {
            priority.setText(recommendation.label);
            priority.setEnabled(!OperationsDashboardAdvisor.ACTION_NONE.equals(recommendation.action));
            priority.setOnClickListener(view -> host.openPriority(recommendation.action));
        }
    }

    private void resetSurface() {
        generation++;
        statusRows.reset();
        priority = null;
        remoteFresh = false;
        flowCanCancel = false;
        summaryLoaded = false;
    }

    void resetBinding() {
        resetSurface();
        lastUpdateClock = "";
    }

    int generation() {
        return generation;
    }

    boolean remoteFresh() {
        return remoteFresh;
    }

    void setRemoteFresh(boolean fresh) {
        remoteFresh = fresh;
    }

    boolean flowCanCancel() {
        return flowCanCancel;
    }

    void setFlowCanCancel(boolean available) {
        flowCanCancel = available;
    }

    interface Host {
        OperationsForegroundConnectionController.Binding binding();
        boolean isVisible(boolean relay);
        String connectionLabel(boolean relay, boolean fresh);
        boolean remindersAvailable();
        void openStatusRow(Row row);
        void openPriority(String action);
        void onMonitor(JSONObject monitor, boolean relay, boolean fresh);
    }
}
