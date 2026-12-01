package com.colorvision.xcviewer;

import static com.colorvision.xcviewer.OperationsCapabilitySummary.PATH_APPLICATION;
import static com.colorvision.xcviewer.OperationsCapabilitySummary.PATH_FAILURE_EVIDENCE;
import static com.colorvision.xcviewer.OperationsCapabilitySummary.PATH_MESSAGE_CHANNEL;
import static com.colorvision.xcviewer.OperationsCapabilitySummary.PATH_PERFORMANCE;
import static com.colorvision.xcviewer.OperationsCapabilitySummary.PATH_RECENT_EVENTS;
import static com.colorvision.xcviewer.OperationsCapabilitySummary.PATH_SERVICE_HEALTH;

import java.util.Map;

/** Maps displayed dashboard, recent-event, and verified direct-triage actions to routes. */
final class OperationsSurfaceRoutes {
    private static final String PATH_FLOW = "/ops/v1/flow/runtime";
    private static final String PATH_DEVICE_HEALTH = "/ops/v1/devices/health";

    private final Map<Route, Runnable> routes;
    private final Detail openDirectDetail;
    private final Detail openRelayDetail;
    private final Runnable setProblemsParent;
    private final Review prepareReview;

    OperationsSurfaceRoutes(Map<Route, Runnable> routes, Detail openDirectDetail, Detail openRelayDetail,
            Runnable setProblemsParent, Review prepareReview) {
        this.routes = routes;
        this.openDirectDetail = openDirectDetail;
        this.openRelayDetail = openRelayDetail;
        this.setProblemsParent = setProblemsParent;
        this.prepareReview = prepareReview;
    }

    void dashboardRow(OperationsDashboardStatusFormatter.Row row, boolean relay) {
        switch (row) {
            case APPLICATION:
                openDirectDetail.open(PATH_APPLICATION);
                return;
            case FLOW:
                monitorDetail("flow", PATH_FLOW, relay);
                return;
            case DEVICES:
                monitorDetail("devices", PATH_DEVICE_HEALTH, relay);
                return;
            case MESSAGES:
                monitorDetail("message", PATH_MESSAGE_CHANNEL, relay);
                return;
            case ALERTS:
                open(Route.PROBLEMS);
                return;
            case PERFORMANCE:
                monitorDetail("performance", PATH_PERFORMANCE, relay);
                return;
            case RECOVERY:
                liveMonitor("recovery", relay);
        }
    }

    void dashboardPriority(String action, boolean relay) {
        switch (action) {
            case OperationsDashboardAdvisor.ACTION_CONNECTION_CHECK:
                open(Route.CONNECTION_CHECK);
                return;
            case OperationsDashboardAdvisor.ACTION_FLOW:
            case OperationsDashboardAdvisor.ACTION_MONITOR:
                liveMonitor("flow", relay);
                return;
            case OperationsDashboardAdvisor.ACTION_DEVICES:
                monitorDetail("devices", PATH_DEVICE_HEALTH, relay);
                return;
            case OperationsDashboardAdvisor.ACTION_MESSAGE:
                monitorDetail("message", PATH_MESSAGE_CHANNEL, relay);
                return;
            case OperationsDashboardAdvisor.ACTION_ALERTS:
                open(Route.PROBLEMS);
                return;
            case OperationsDashboardAdvisor.ACTION_PERFORMANCE:
                monitorDetail("performance", PATH_PERFORMANCE, relay);
                return;
            case OperationsDashboardAdvisor.ACTION_NOTIFICATION_SETTINGS:
                open(Route.NOTIFICATION_SETTINGS);
        }
    }

    private void monitorDetail(String relaySection, String directPath, boolean relay) {
        if (relay) {
            openRelayDetail.open(relaySection);
        } else if (PATH_DEVICE_HEALTH.equals(directPath)) {
            open(Route.DEVICE_HEALTH);
        } else {
            openDirectDetail.open(directPath);
        }
    }

    private void liveMonitor(String relaySection, boolean relay) {
        if (relay) {
            openRelayDetail.open(relaySection);
        } else {
            open(Route.LIVE_MONITOR);
        }
    }

    void recentEvent(String action) {
        switch (action) {
            case OperationsRecentEventsPresentation.ACTION_CONNECTION_CHECK:
                open(Route.CONNECTION_CHECK);
                return;
            case OperationsRecentEventsPresentation.ACTION_MESSAGE_CHANNEL:
                openDirectDetail.open(PATH_MESSAGE_CHANNEL);
                return;
            case OperationsRecentEventsPresentation.ACTION_DEVICE_HEALTH:
                open(Route.DEVICE_HEALTH);
                return;
            case OperationsRecentEventsPresentation.ACTION_SERVICE_HEALTH:
                openDirectDetail.open(PATH_SERVICE_HEALTH);
                return;
            case OperationsRecentEventsPresentation.ACTION_LIVE_MONITOR:
                open(Route.LIVE_MONITOR);
        }
    }

    void directTriage(String action, OperationsTriagePresentation.Finding finding) {
        switch (action) {
            case "triage.events.view":
                reviewedDetail(PATH_RECENT_EVENTS, finding);
                return;
            case "triage.window.show":
                open(Route.SHOW_WINDOW);
                return;
            case "triage.jobs.review":
                setProblemsParent.run();
                open(Route.JOBS);
                return;
            case "triage.services.view":
                reviewedDetail(PATH_SERVICE_HEALTH, finding);
                return;
            case "triage.mqtt.restart.request":
                open(Route.CONFIRM_MQTT_RESTART);
                return;
            case "triage.devices.view":
                prepareReview.prepare(finding);
                open(Route.DEVICE_HEALTH);
                return;
            case "triage.messaging.view":
                reviewedDetail(PATH_MESSAGE_CHANNEL, finding);
                return;
            case "triage.messaging.reconnect.request":
                open(Route.CONFIRM_MESSAGE_RECOVERY);
                return;
            case "triage.failures.view":
                reviewedDetail(PATH_FAILURE_EVIDENCE, finding);
                return;
            case "triage.performance.view":
                reviewedDetail(PATH_PERFORMANCE, finding);
                return;
            case "triage.application.view":
                reviewedDetail(PATH_APPLICATION, finding);
        }
    }

    private void reviewedDetail(String path, OperationsTriagePresentation.Finding finding) {
        setProblemsParent.run();
        openDirectDetail.open(path);
        prepareReview.prepare(finding);
    }

    private void open(Route route) {
        routes.get(route).run();
    }

    enum Route {
        CONNECTION_CHECK,
        DEVICE_HEALTH,
        LIVE_MONITOR,
        PROBLEMS,
        NOTIFICATION_SETTINGS,
        JOBS,
        SHOW_WINDOW,
        CONFIRM_MQTT_RESTART,
        CONFIRM_MESSAGE_RECOVERY
    }

    interface Detail {
        void open(String path);
    }

    interface Review {
        void prepare(OperationsTriagePresentation.Finding finding);
    }
}
