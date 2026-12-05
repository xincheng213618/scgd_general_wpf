package com.colorvision.xcviewer;

import android.view.View;

import com.google.android.material.snackbar.Snackbar;

import org.json.JSONObject;

final class OperationsOverviewSession {
    private final AppPreferences preferences;
    private final OperationsActivityLayout layout;
    private final OperationsForegroundConnectionController connection;
    private final OperationsDashboardController dashboard;
    private final Host host;
    private boolean refreshing;

    OperationsOverviewSession(AppPreferences preferences, OperationsActivityLayout layout,
            OperationsForegroundConnectionController connection, OperationsDashboardController dashboard, Host host) {
        this.preferences = preferences;
        this.layout = layout;
        this.connection = connection;
        this.dashboard = dashboard;
        this.host = host;
    }

    boolean isRefreshing() {
        return refreshing;
    }

    boolean summaryVisible() {
        return host.summaryVisible();
    }

    void openDirect(JSONObject application, JSONObject monitor) {
        if (!host.enter(false, null)) {
            return;
        }
        dashboard.showDirect();
        host.scheduleHeartbeat();
        host.ensureWatch();
        if (host.openPending()) {
            return;
        }
        if (application == null) {
            host.readApplication();
        } else {
            dashboard.showVerifiedApplication(application);
        }
        if (monitor == null) {
            dashboard.readDirectMonitor();
        } else {
            dashboard.updateDirectMonitor(monitor);
        }
    }

    void openRelay(JSONObject response) {
        if (host.enter(true, response)) {
            dashboard.showRelay(response);
            if (!host.openPending()) {
                host.scheduleHeartbeat();
                host.ensureWatch();
            }
        }
    }

    void onDirect(JSONObject response, boolean readApplication, boolean hasApplicationResponse) {
        if (readApplication || (host.usingRelay() && hasApplicationResponse)) {
            openDirect(response, null);
            finishRefresh(OperationsDashboardRefreshPolicy.completionMessage(true, false, false, true));
            return;
        }
        JSONObject monitor = null;
        if (hasApplicationResponse) {
            dashboard.updateApplication(response);
        } else {
            monitor = response.optJSONObject("data");
        }
        if (host.usingRelay()) {
            openDirect(null, monitor);
        } else {
            if (host.summaryVisible()) {
                dashboard.showChannelState(false);
            }
            dashboard.updateDirectMonitor(monitor);
            host.scheduleHeartbeat();
        }
        finishRefresh(OperationsDashboardRefreshPolicy.completionMessage(true, monitor != null, false, true));
    }

    void onRelay(JSONObject response, boolean opening) {
        if (opening) {
            openRelay(response);
            return;
        }
        boolean fresh = new OperationsRemoteCapabilityPolicy(response, System.currentTimeMillis()).fresh;
        boolean hasMonitor = OperationsRemoteMonitorPresentation.monitor(response) != null;
        boolean monitorChanged = hasMonitor != (OperationsRemoteMonitorPresentation.monitor(host.cachedRelay()) != null);
        boolean rebuild = OperationsRelayPolicy.shouldRebuildDashboardForFreshness(
                host.summaryVisible(), dashboard.remoteFresh(), fresh) || (host.summaryVisible() && monitorChanged);
        if (!host.usingRelay() || rebuild) {
            openRelay(response);
        } else {
            host.cacheRelay(response);
            if (host.summaryVisible()) {
                dashboard.updateRelay(response);
                layout.progress.setVisibility(View.GONE);
            }
            host.scheduleHeartbeat();
        }
        finishRefresh(OperationsDashboardRefreshPolicy.completionMessage(true, hasMonitor, true, fresh));
    }

    boolean requestRefresh() {
        OperationsDashboardRefreshPolicy.Decision decision = OperationsDashboardRefreshPolicy.decide(
                host.resumed(), host.pageVisible(), host.summaryVisible(), preferences.hasOperationsProfile(),
                connection.binding() != null, connection.hasForegroundAttempt());
        if (decision == OperationsDashboardRefreshPolicy.Decision.REJECT) {
            layout.dashboardRefresh.setRefreshing(false);
            return false;
        }
        refreshing = true;
        layout.dashboardRefresh.setRefreshing(true);
        layout.dashboardRefresh.announceForAccessibility("正在刷新运维状态");
        host.refreshHeader();
        if (!host.usingRelay()) {
            host.readApplication();
        }
        if (decision == OperationsDashboardRefreshPolicy.Decision.START) {
            connection.cancelHeartbeat();
            host.runHeartbeat();
        }
        return true;
    }

    void finishRefresh(String message) {
        boolean showResult = refreshing;
        cancelRefresh();
        if (showResult && host.resumed() && message != null && !message.isEmpty()) {
            Snackbar.make(layout.dashboardRefresh, message, Snackbar.LENGTH_SHORT).show();
        }
    }

    void cancelRefresh() {
        refreshing = false;
        layout.dashboardRefresh.setRefreshing(false);
        host.refreshHeader();
    }

    interface Host {
        boolean enter(boolean relay, JSONObject snapshot);
        boolean resumed();
        boolean pageVisible();
        boolean summaryVisible();
        boolean usingRelay();
        boolean openPending();
        JSONObject cachedRelay();
        void cacheRelay(JSONObject snapshot);
        void refreshHeader();
        void readApplication();
        void ensureWatch();
        void scheduleHeartbeat();
        void runHeartbeat();
    }
}
