package com.colorvision.xcviewer;

import static com.colorvision.xcviewer.OperationsTriageDetailReviewPresentation.SURFACE_APPLICATION;
import static com.colorvision.xcviewer.OperationsTriageDetailReviewPresentation.SURFACE_DEVICE_HEALTH;
import static com.colorvision.xcviewer.OperationsTriageDetailReviewPresentation.SURFACE_FAILURE_EVIDENCE;
import static com.colorvision.xcviewer.OperationsTriageDetailReviewPresentation.SURFACE_MESSAGE_CHANNEL;
import static com.colorvision.xcviewer.OperationsTriageDetailReviewPresentation.SURFACE_PERFORMANCE;
import static com.colorvision.xcviewer.OperationsTriageDetailReviewPresentation.SURFACE_RECENT_EVENTS;
import static com.colorvision.xcviewer.OperationsTriageDetailReviewPresentation.SURFACE_SERVICE_HEALTH;
import static com.colorvision.xcviewer.OperationsCapabilitySummary.PATH_RECENT_EVENTS;

import android.app.Activity;
import android.view.View;
import android.widget.Button;
import android.widget.LinearLayout;

import com.google.android.material.snackbar.Snackbar;

import org.json.JSONObject;

import java.util.concurrent.ExecutorService;
import java.util.concurrent.Future;

/** Owns the finding, pairing and refreshed evidence behind a detail-page review. */
final class OperationsTriageDetailReviewController {
    private final Activity activity;
    private final AppPreferences preferences;
    private final ExecutorService worker;
    private final OperationsActivityLayout layout;
    private final OperationsDashboardUi ui;
    private final OperationsProblemCenterController problemCenter;
    private final OperationsProblemBadgeController badge;
    private final Host host;
    private Session current;
    private Future<?> readWork;
    private LinearLayout reviewActions;
    private DeviceHealthBottomSheet.ReviewHandle deviceReview;

    OperationsTriageDetailReviewController(Activity activity, AppPreferences preferences,
            ExecutorService worker, OperationsActivityLayout layout, OperationsDashboardUi ui,
            OperationsProblemCenterController problemCenter, OperationsProblemBadgeController badge, Host host) {
        this.activity = activity;
        this.preferences = preferences;
        this.worker = worker;
        this.layout = layout;
        this.ui = ui;
        this.problemCenter = problemCenter;
        this.badge = badge;
        this.host = host;
    }

    void prepare(OperationsTriagePresentation.Finding finding, OperationsForegroundConnectionController.Binding binding) {
        clear();
        String surface = finding == null ? "" : OperationsTriageDetailReviewPresentation.surfaceFor(finding);
        if (binding != null && !surface.isEmpty() && isPairingActive(binding)) {
            current = new Session(binding, finding, surface);
        }
    }

    boolean hasChangedTarget() {
        return current != null && !isPairingActive(current.binding);
    }

    void addAction() {
        Session session = current;
        if (session == null || session.finding == null || !isPairingActive(session.binding)) {
            return;
        }
        reviewActions = new LinearLayout(activity);
        reviewActions.setOrientation(LinearLayout.VERTICAL);
        LinearLayout.LayoutParams params = new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT);
        params.bottomMargin = dp(8);
        layout.actions.addView(reviewActions, params);
        refreshAction();
    }

    void refreshAction() {
        Session session = current;
        if (session == null) {
            return;
        }
        OperationsTriageDetailReviewPresentation.ViewModel presentation =
                OperationsTriageDetailReviewPresentation.from(
                        session.finding, session.inFlight, evidenceUpdating(session.surface));
        if (deviceReview != null) {
            deviceReview.update(presentation);
        }
        if (reviewActions == null) {
            return;
        }
        reviewActions.removeAllViews();
        reviewActions.setVisibility(presentation.visible ? View.VISIBLE : View.GONE);
        if (!presentation.visible) {
            return;
        }
        boolean offerMqttRestart = SURFACE_SERVICE_HEALTH.equals(session.surface)
                && findingOffersMqttRestart(session.finding) && host.canRestartMqtt();
        boolean singleColumn = AppResponsiveLayout.usesSingleColumn(
                activity.getResources().getConfiguration().screenWidthDp,
                activity.getResources().getConfiguration().fontScale);
        reviewActions.setOrientation(offerMqttRestart && !singleColumn
                ? LinearLayout.HORIZONTAL : LinearLayout.VERTICAL);
        if (offerMqttRestart) {
            boolean restarting = host.isMqttRestarting();
            Button maintenance = ui.dashboardPrimaryButton(
                    restarting ? "正在重启 MQTT…" : "重启 MQTT 服务",
                    view -> {
                        if (isCurrent(session)) {
                            host.confirmRestartMqtt();
                        }
                    });
            maintenance.setEnabled(!restarting && !session.inFlight && !host.isDetailRefreshing());
            maintenance.setContentDescription(restarting ? "正在重启固定 MQTT 服务，完成前不能重复提交"
                    : "重启固定 MQTT 服务，需要确认；不能选择其他服务、命令、路径或参数");
            reviewActions.addView(maintenance, actionParams(singleColumn, false));
        }
        Button review = session.finding.acknowledged
                ? ui.dashboardButton(presentation.label, view -> setAcknowledged(session, false))
                : ui.dashboardTonalButton(presentation.label, view -> setAcknowledged(session, true));
        review.setEnabled(presentation.enabled);
        review.setContentDescription(presentation.contentDescription);
        reviewActions.addView(review, actionParams(singleColumn || !offerMqttRestart, offerMqttRestart));
    }

    private LinearLayout.LayoutParams actionParams(boolean singleColumn, boolean afterFirst) {
        LinearLayout.LayoutParams params = singleColumn
                ? new LinearLayout.LayoutParams(
                        LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT)
                : new LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1);
        if (afterFirst) {
            params.setMargins(singleColumn ? 0 : dp(8), singleColumn ? dp(8) : 0, 0, 0);
        }
        return params;
    }

    private static boolean findingOffersMqttRestart(OperationsTriagePresentation.Finding finding) {
        for (OperationsTriagePresentation.Action action : finding.actions) {
            if ("triage.mqtt.restart.request".equals(action.actionId)) {
                return true;
            }
        }
        return false;
    }

    DeviceReview deviceReviewFor(OperationsForegroundConnectionController.Binding binding) {
        Session session = current;
        if (session == null || !SURFACE_DEVICE_HEALTH.equals(session.surface)
                || session.binding != binding || session.finding == null || !isPairingActive(binding)) {
            return null;
        }
        return new DeviceReview(session, OperationsTriageDetailReviewPresentation.from(session.finding, session.inFlight));
    }

    void attachDeviceReview(DeviceReview review, DeviceHealthBottomSheet.ReviewHandle handle) {
        if (review != null && current == review.session) {
            deviceReview = handle;
        }
    }

    private void setAcknowledged(Session session, boolean acknowledged) {
        if (!isCurrent(session) || session.inFlight || session.finding == null) {
            return;
        }
        if (!evidenceUpdating(session.surface).isEmpty()) {
            showFeedback(session, evidenceName(session.surface) + "正在更新 · 完成后再复核", "", null);
            return;
        }
        session.inFlight = true;
        refreshAction();
        readWork = worker.submit(() -> {
            try {
                OperationsApiClient direct = session.binding.direct;
                JSONObject report = OperationsProblemCenterController.readDirectReport(direct);
                OperationsRecentEventsRefreshPresentation.Snapshot recentEvents = null;
                if (SURFACE_RECENT_EVENTS.equals(session.surface)) {
                    JSONObject response = direct.get(PATH_RECENT_EVENTS);
                    JSONObject data = response.optJSONObject("data");
                    recentEvents = OperationsRecentEventsRefreshPresentation.capture(data == null ? response : data);
                }
                OperationsRecentEventsRefreshPresentation.Snapshot events = recentEvents;
                activity.runOnUiThread(() -> finishReview(session, acknowledged, report, events));
            } catch (Exception ex) {
                activity.runOnUiThread(() -> failReview(session, ex));
            }
        });
    }

    private void finishReview(Session session, boolean acknowledged,
            JSONObject report, OperationsRecentEventsRefreshPresentation.Snapshot events) {
        if (!completeRead(session)) {
            return;
        }
        long now = System.currentTimeMillis();
        String hostId = session.binding.hostId;
        OperationsTriagePresentation.Finding previous = session.finding;
        OperationsTriagePresentation.ViewModel latestModel = OperationsProblemCenterController.directModel(
                preferences, hostId, report, true, now);
        OperationsTriagePresentation.Finding latest =
                OperationsTriageDetailReviewPresentation.findCurrent(latestModel, previous);
        session.finding = latest;
        if (latest == null) {
            applyEvidence(session, latestModel, report, now);
            showFeedback(session, "最新问题报告已不再包含此问题，无需复核", "", null);
            return;
        }

        boolean evidenceChanged = !previous.revision.equals(latest.revision);
        boolean hasUnseenEvidence = SURFACE_RECENT_EVENTS.equals(session.surface)
                ? OperationsRecentEventsRefreshPresentation.hasNewEvidence(host.recentEventsSnapshot(), events)
                : evidenceChanged;
        if (OperationsTriageDetailReviewPresentation.requiresEvidenceRefresh(latest, acknowledged, hasUnseenEvidence)) {
            applyEvidence(session, latestModel, report, now);
            showFeedback(session, refreshPrompt(session.surface), "刷新", () -> refreshEvidence(session));
            return;
        }

        boolean stateAlreadyMatched = latest.acknowledged == acknowledged;
        if (!stateAlreadyMatched) {
            preferences.saveOperationsTriageFindingAcknowledged(hostId,
                    latest.findingId, latest.revision, acknowledged, now);
            latestModel = OperationsProblemCenterController.directModel(preferences, hostId, report, false, now);
            session.finding = OperationsTriageDetailReviewPresentation.findCurrent(latestModel, latest);
        }
        applyEvidence(session, latestModel, report, now);
        if (OperationsAttentionNotificationReconciliation.shouldClear(preferences.getOperationsWatchState(), latestModel)) {
            OperationsWatchService.dismissAttentionNotification(activity, hostId);
        }
        String message;
        if (acknowledged) {
            message = stateAlreadyMatched ? "最新证据已在此手机复核"
                    : evidenceChanged ? "已按最新证据复核；电脑状态未改变"
                    : "已在此手机复核；电脑状态未改变，新证据会自动重新出现";
        } else {
            message = stateAlreadyMatched ? evidenceChanged ? "检测到更新证据，当前已经是待复核"
                    : "当前证据已经是待复核" : "已恢复为待复核";
        }
        boolean offerUndo = acknowledged && !stateAlreadyMatched;
        showFeedback(session, message, offerUndo ? "撤销" : "",
                offerUndo ? () -> setAcknowledged(session, false) : null);
    }

    private void applyEvidence(Session session, OperationsTriagePresentation.ViewModel model, JSONObject report, long now) {
        if (SURFACE_DEVICE_HEALTH.equals(session.surface)) {
            problemCenter.replaceWithReviewedReport(session.binding, report);
        } else {
            badge.applyAuthoritativeDirect(model, now);
        }
        refreshAction();
    }

    private void failReview(Session session, Exception failure) {
        if (!completeRead(session)) {
            return;
        }
        refreshAction();
        showFeedback(session, "复核未完成 · " + OperationsErrorPresentation.readable(failure), "", null);
    }

    private boolean isCurrent(Session session) {
        if (current != session || !isPairingActive(session.binding) || activity.isFinishing()
                || activity.isDestroyed() || !host.isDashboardVisible()) {
            return false;
        }
        if (SURFACE_DEVICE_HEALTH.equals(session.surface)) {
            return OperationsDestinationState.TRIAGE.equals(host.destination())
                    && deviceReview != null && deviceReview.isShowing();
        }
        return OperationsDestinationState.CAPABILITY_DETAIL.equals(host.destination())
                && OperationsTriageDetailReviewPresentation.detailPath(session.surface).equals(host.detailPath());
    }

    private String evidenceUpdating(String surface) {
        return OperationsTriageDetailReviewPresentation.evidenceUpdating(surface, host.detailPath(),
                host.isDetailRefreshing(), host.isRecoveringMessages(), host.isMqttRestarting());
    }

    private boolean completeRead(Session session) {
        if (current != session) {
            return false;
        }
        readWork = null;
        session.inFlight = false;
        return isCurrent(session);
    }

    private boolean isPairingActive(OperationsForegroundConnectionController.Binding binding) {
        return preferences.isActiveOperationsPairing(binding.hostId, binding.revision);
    }

    private void refreshEvidence(Session session) {
        if (!isCurrent(session)) {
            return;
        }
        if (SURFACE_DEVICE_HEALTH.equals(session.surface)) {
            deviceReview.dismiss();
            host.refreshDeviceHealth();
        } else {
            host.refreshDashboardDetail();
        }
    }

    private static String refreshPrompt(String surface) {
        switch (surface) {
            case SURFACE_DEVICE_HEALTH: return "发现更新证据 · 请先刷新设备状态后再复核";
            case SURFACE_MESSAGE_CHANNEL: return "发现更新证据 · 请先刷新消息通道后再复核";
            case SURFACE_SERVICE_HEALTH: return "发现更新证据 · 请先刷新服务状态后再复核";
            case SURFACE_FAILURE_EVIDENCE: return "发现更新证据 · 请先刷新故障证据后再复核";
            case SURFACE_PERFORMANCE: return "发现更新证据 · 请先刷新性能状态后再复核";
            case SURFACE_APPLICATION: return "发现更新证据 · 请先刷新应用概况后再复核";
            default: return "发现更新证据 · 请先刷新近期事件后再复核";
        }
    }

    private static String evidenceName(String surface) {
        switch (surface) {
            case SURFACE_SERVICE_HEALTH: return "服务证据";
            case SURFACE_FAILURE_EVIDENCE: return "故障证据";
            case SURFACE_PERFORMANCE: return "响应证据";
            case SURFACE_APPLICATION: return "应用状态";
            default: return "消息证据";
        }
    }

    private void showFeedback(Session session, String message, String actionLabel, Runnable action) {
        if (SURFACE_DEVICE_HEALTH.equals(session.surface) && deviceReview != null && deviceReview.isShowing()) {
            deviceReview.showMessage(message, actionLabel, action);
            return;
        }
        Snackbar snackbar = Snackbar.make(layout.snackbarHost, message, Snackbar.LENGTH_LONG);
        if (!actionLabel.isEmpty() && action != null) {
            snackbar.setAction(actionLabel, view -> action.run());
        }
        snackbar.show();
    }

    void clear() {
        current = null;
        if (readWork != null) {
            readWork.cancel(true);
            readWork = null;
        }
        reviewActions = null;
        if (deviceReview != null) {
            if (deviceReview.isShowing()) {
                deviceReview.dismiss();
            }
            deviceReview = null;
        }
    }

    private int dp(int value) {
        return Math.round(value * activity.getResources().getDisplayMetrics().density);
    }

    interface Host {
        boolean isDashboardVisible();
        String destination();
        String detailPath();
        boolean canRestartMqtt();
        boolean isMqttRestarting();
        boolean isDetailRefreshing();
        boolean isRecoveringMessages();
        OperationsRecentEventsRefreshPresentation.Snapshot recentEventsSnapshot();
        void confirmRestartMqtt();
        void refreshDeviceHealth();
        void refreshDashboardDetail();
    }

    final class DeviceReview {
        private final Session session;
        final OperationsTriageDetailReviewPresentation.ViewModel presentation;

        private DeviceReview(Session session, OperationsTriageDetailReviewPresentation.ViewModel presentation) {
            this.session = session;
            this.presentation = presentation;
        }

        void setAcknowledged(boolean acknowledged) {
            OperationsTriageDetailReviewController.this.setAcknowledged(session, acknowledged);
        }
    }

    private static final class Session {
        final OperationsForegroundConnectionController.Binding binding;
        final String surface;
        OperationsTriagePresentation.Finding finding;
        boolean inFlight;

        Session(OperationsForegroundConnectionController.Binding binding, OperationsTriagePresentation.Finding finding,
                String surface) {
            this.binding = binding;
            this.finding = finding;
            this.surface = surface;
        }
    }
}
