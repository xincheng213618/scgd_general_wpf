package com.colorvision.xcviewer;

import android.view.View;

import org.json.JSONObject;

import static com.colorvision.xcviewer.OperationsCapabilitySummary.PATH_APPLICATION;
import static com.colorvision.xcviewer.OperationsCapabilitySummary.PATH_AUDIT;
import static com.colorvision.xcviewer.OperationsCapabilitySummary.PATH_FAILURE_EVIDENCE;
import static com.colorvision.xcviewer.OperationsCapabilitySummary.PATH_MESSAGE_CHANNEL;
import static com.colorvision.xcviewer.OperationsCapabilitySummary.PATH_PERFORMANCE;
import static com.colorvision.xcviewer.OperationsCapabilitySummary.PATH_RECENT_EVENTS;
import static com.colorvision.xcviewer.OperationsCapabilitySummary.PATH_SERVICE_HEALTH;

final class OperationsCapabilityPage {
    private final OperationsActivityLayout layout;
    private final OperationsCapabilityDetailsView details;
    private final OperationsCapabilityReader reader;
    private final OperationsDashboardController dashboard;
    private final OperationsMaintenanceController maintenance;
    private final Host host;
    private String detailPath = "";
    private boolean refreshing;

    OperationsCapabilityPage(OperationsActivityLayout layout, OperationsCapabilityDetailsView details,
            OperationsCapabilityReader reader, OperationsDashboardController dashboard,
            OperationsMaintenanceController maintenance, Host host) {
        this.layout = layout;
        this.details = details;
        this.reader = reader;
        this.dashboard = dashboard;
        this.maintenance = maintenance;
        this.host = host;
    }

    String path() {
        return detailPath;
    }

    boolean isRefreshing() {
        return refreshing;
    }

    void open(String path) {
        details.reset();
        detailPath = path;
        host.refreshLayout();
        layout.title.setTitle(OperationsDashboardDetailPresentation.forPath(path).title);
        layout.actions.removeAllViews();
        read(path, false);
    }

    void refreshDetail() {
        if (!detailPath.isEmpty() && !refreshing) {
            details.compareRecentEventsOnNextRead(PATH_RECENT_EVENTS.equals(detailPath));
            read(detailPath, false);
        }
    }

    void leavePage() {
        reader.leavePage();
        detailPath = "";
        refreshing = false;
        details.reset();
    }

    void read(String path, boolean dashboardSnapshot) {
        int dashboardGeneration = dashboard.generation();
        int pageGeneration = host.pageGeneration();
        OperationsForegroundConnectionController.Binding target = host.binding();
        boolean structured = !dashboardSnapshot && path.equals(detailPath);
        if (structured) {
            refreshing = true;
            host.refreshHeader();
            if (hasReview(path)) {
                host.refreshReviewAction();
            }
        }
        host.prepareRead(dashboardSnapshot);
        layout.progress.setVisibility(View.VISIBLE);
        layout.state.setText(dashboardSnapshot ? host.directConnectionState() : "正在读取…");
        reader.read(target, path, dashboardSnapshot, (response, failure) -> {
            boolean visible = dashboardSnapshot
                    ? dashboard.ownsDirectRead(dashboardGeneration, target == null ? null : target.direct)
                    : host.ownsPage(pageGeneration);
            if (!visible || (structured && !path.equals(detailPath))) {
                return;
            }
            if (structured) {
                refreshing = false;
                host.refreshHeader();
            }
            layout.progress.setVisibility(View.GONE);
            if (failure == null) {
                showResponse(path, response, structured, dashboardSnapshot);
            } else {
                showFailure(path, failure, structured, dashboardSnapshot);
            }
        });
    }

    void renderMessageChannel() {
        if (PATH_MESSAGE_CHANNEL.equals(detailPath)) {
            details.showMessageChannel(maintenance.isRecoveringMessages(), maintenance::confirmMessageRecovery);
        }
    }

    private void showResponse(String path, JSONObject response, boolean structured, boolean dashboardSnapshot) {
        if (PATH_APPLICATION.equals(path)) {
            dashboard.updateApplication(response);
        }
        if (structured) {
            switch (path) {
                case PATH_APPLICATION:
                    layout.state.setText(host.directConnectionState());
                    layout.details.setText(OperationsCapabilitySummary.format(path, response));
                    layout.detailsCard.setVisibility(View.VISIBLE);
                    layout.actions.removeAllViews();
                    host.addReviewAction();
                    return;
                case PATH_PERFORMANCE:
                    details.showPerformance(response, false, host::openPerformanceMonitor);
                    return;
                case PATH_FAILURE_EVIDENCE:
                    details.showFailureEvidence(response);
                    return;
                case PATH_SERVICE_HEALTH:
                    details.showServiceHealth(response);
                    return;
                case PATH_RECENT_EVENTS:
                    details.showRecentEvents(response, host::openRecentEventAction);
                    return;
                case PATH_AUDIT:
                    details.showAudit(response);
                    return;
                case PATH_MESSAGE_CHANNEL:
                    details.updateMessageChannel(response);
                    renderMessageChannel();
                    return;
                default:
                    break;
            }
        }
        layout.state.setText(dashboardSnapshot || PATH_APPLICATION.equals(path)
                ? host.directConnectionState() : OperationsCapabilitySummary.heading(path));
        layout.details.setText(OperationsCapabilitySummary.format(path, response));
        layout.detailsCard.setVisibility(View.VISIBLE);
    }

    private void showFailure(String path, Exception failure, boolean structured, boolean dashboardSnapshot) {
        if (structured && PATH_RECENT_EVENTS.equals(path)) {
            details.compareRecentEventsOnNextRead(false);
        }
        if (structured && hasReview(path)) {
            host.refreshReviewAction();
        }
        if (dashboardSnapshot) {
            dashboard.applicationUnavailable();
        }
        layout.state.setText(dashboardSnapshot ? host.directConnectionState() : "读取失败");
        layout.details.setText(OperationsErrorPresentation.readable(failure));
        layout.detailsCard.setVisibility(View.VISIBLE);
    }

    private static boolean hasReview(String path) {
        return PATH_MESSAGE_CHANNEL.equals(path) || PATH_SERVICE_HEALTH.equals(path)
                || PATH_FAILURE_EVIDENCE.equals(path) || PATH_PERFORMANCE.equals(path) || PATH_APPLICATION.equals(path);
    }

    interface Host {
        int pageGeneration();
        boolean ownsPage(int generation);
        OperationsForegroundConnectionController.Binding binding();
        void prepareRead(boolean dashboardSnapshot);
        void refreshLayout();
        void refreshHeader();
        void addReviewAction();
        void refreshReviewAction();
        String directConnectionState();
        void openPerformanceMonitor();
        void openRecentEventAction(String action);
    }
}
