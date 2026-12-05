package com.colorvision.xcviewer;

import android.app.Activity;
import android.view.Gravity;
import android.view.View;
import android.widget.Button;
import android.widget.LinearLayout;
import android.widget.Toast;

import com.google.android.material.snackbar.Snackbar;

import org.json.JSONObject;

import java.util.HashMap;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.concurrent.Future;

/** Owns one Problems visit, its evidence request and its local review actions. */
final class OperationsProblemCenterController {
    private final Activity activity;
    private final AppPreferences preferences;
    private final ThemeManager theme;
    private final OperationsActivityLayout layout;
    private final OperationsDashboardUi ui;
    private final OperationsShellNavigationView navigation;
    private final OperationsProblemBadgeController badge;
    private final Host host;
    private final OperationsProblemCenterState state = new OperationsProblemCenterState();
    private final ExecutorService worker = Executors.newFixedThreadPool(2);
    private Session current;
    private Future<?> refreshWork;
    private OperationsProblemCenterStatusView statusView;
    private Button fleetCheck;
    private Button selfCheck;
    private Snackbar failureFeedback;

    OperationsProblemCenterController(Activity activity, AppPreferences preferences, ThemeManager theme,
            OperationsActivityLayout layout, OperationsDashboardUi ui, OperationsShellNavigationView navigation,
            OperationsProblemBadgeController badge, Host host) {
        this.activity = activity;
        this.preferences = preferences;
        this.theme = theme;
        this.layout = layout;
        this.ui = ui;
        this.navigation = navigation;
        this.badge = badge;
        this.host = host;
    }

    boolean isOpen() {
        return current != null;
    }

    boolean hasChangedTarget() {
        return current != null && !targetIsActive(current);
    }

    boolean isVisible(String hostId, boolean relay) {
        Session session = current;
        return session != null && session.binding.hostId.equals(hostId)
                && session.relay == relay && isCurrent(session);
    }

    boolean isRefreshing() {
        return state.isRefreshing();
    }

    boolean isOpenFor(OperationsForegroundConnectionController.Binding binding, boolean relay) {
        return current != null && current.binding == binding && current.relay == relay;
    }

    void open(OperationsForegroundConnectionController.Binding binding, boolean relay, JSONObject initialReport) {
        leave();
        if (binding == null) {
            return;
        }
        current = new Session(binding, relay);
        state.enter(binding.hostId, relay, initialReport);
        render(false);
        refresh();
    }

    boolean refresh() {
        Session session = current;
        if (!isCurrent(session)) {
            return false;
        }
        OperationsProblemCenterState.Request request = state.beginRefresh();
        if (request == null) {
            return true;
        }
        dismissFailureFeedback();
        if (!session.relay) {
            badge.cancelDirectRead(false);
        }
        renderRefreshStatus();
        refreshWork = worker.submit(() -> {
            try {
                JSONObject report = session.relay ? session.binding.relay.getSnapshot()
                        : readDirectReport(session.binding.direct);
                activity.runOnUiThread(() -> finishRefresh(session, request, report, null));
            } catch (Exception ex) {
                activity.runOnUiThread(() -> finishRefresh(
                        session, request, null, OperationsErrorPresentation.readable(ex)));
            }
        });
        return true;
    }

    static JSONObject readDirectReport(OperationsApiClient direct) throws Exception {
        JSONObject report = direct.get("/ops/v1/triage").optJSONObject("data");
        if (report == null) {
            throw new IllegalStateException("incomplete_triage_response");
        }
        return report;
    }

    private void finishRefresh(Session session, OperationsProblemCenterState.Request request,
            JSONObject report, String error) {
        if (!isCurrent(session) || !state.finish(request, report, error)) {
            return;
        }
        refreshWork = null;
        if (report != null) {
            if (session.relay) {
                host.onRelayEvidence(report);
            }
            render(true);
            return;
        }
        if (session.relay && state.report() != null) {
            // Re-evaluate the retained signature's age after a failed refresh.
            render(false);
        } else {
            renderRefreshStatus();
        }
        if (layout.dashboardScroll.getScrollY() > 0) {
            failureFeedback = Snackbar.make(layout.snackbarHost,
                    state.report() == null ? R.string.operations_problem_center_load_failed
                            : R.string.operations_problem_center_refresh_failed,
                    Snackbar.LENGTH_LONG);
            failureFeedback.setAction(R.string.operations_problem_center_retry, view -> {
                if (isCurrent(session)) {
                    refresh();
                }
            });
            failureFeedback.show();
        }
    }

    void focusChanged() {
        if (isCurrent(current)) {
            render(false);
        }
    }

    void replaceWithReviewedReport(OperationsForegroundConnectionController.Binding binding, JSONObject report) {
        if (!isOpenFor(binding, false) || !isCurrent(current)) {
            return;
        }
        cancelRefreshWork();
        state.replaceReport(report);
        render(false);
    }

    private void render(boolean reconcile) {
        Session session = current;
        ui.clear();
        if (statusView == null) {
            statusView = OperationsProblemCenterStatusView.create(activity, theme);
        }
        LinearLayout.LayoutParams params = new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT);
        params.bottomMargin = dp(8);
        layout.actions.addView(statusView, params);

        selfCheck = null;
        JSONObject report = state.report();
        if (report == null) {
            selfCheck = ui.dashboardButton("连接自检", view -> openSelfCheck(session));
            ui.addDashboardWideAction(selfCheck);
        }
        renderFleet(session);
        if (report == null) {
            layout.state.setText(session.relay ? "固定中继" : "现场直连");
        } else if (session.relay) {
            renderRelay(session, report, reconcile);
        } else {
            renderDirect(session, report, reconcile);
        }
        renderRefreshStatus();
        navigation.restoreScroll(OperationsDestinationState.TRIAGE);
    }

    void renderRefreshStatus() {
        if (statusView == null) {
            return;
        }
        Session session = current;
        boolean refreshing = state.isRefreshing();
        boolean hasReport = state.report() != null;
        if (refreshing) {
            statusView.showLoading(hasReport);
        } else if (state.error() != null) {
            statusView.showError(hasReport, state.error(), () -> {
                if (isCurrent(session)) {
                    refresh();
                }
            });
        } else {
            statusView.clear();
        }
        if (selfCheck != null) {
            selfCheck.setVisibility(state.error() == null ? View.GONE : View.VISIBLE);
        }
        if (fleetCheck != null) {
            fleetCheck.setEnabled(!refreshing && !host.isFleetCheckInFlight());
            fleetCheck.setContentDescription(fleetCheck.isEnabled() ? "只读巡检全部电脑"
                    : "只读巡检全部电脑，当前电脑问题读取完成后可用");
        }
        host.onRefreshStateChanged();
    }

    private void renderFleet(Session session) {
        fleetCheck = null;
        List<OperationsProfileRegistry.Profile> profiles = preferences.getOperationsProfiles();
        if (profiles.size() <= 1) {
            return;
        }
        OperationsFleetOverview.Assessment fleet = OperationsFleetOverview.assess(profiles, System.currentTimeMillis());
        ui.addDashboardSection("全部电脑状态");
        ui.addDashboardInfoCard(fleet.summary
                + "\n这里汇总手机最近十分钟内已有的脱敏守护结果；待巡检表示记录尚未建立或已经过期。");
        fleetCheck = ui.dashboardPrimaryButton("只读巡检全部电脑", view -> {
            if (isCurrent(session)) {
                host.refreshFleet();
            }
        });
        ui.addDashboardWideAction(fleetCheck);

        List<OperationsFleetOverview.Problem> problems = fleet.problemsExcluding(session.binding.hostId);
        if (!problems.isEmpty()) {
            ui.addDashboardSection("其他电脑需关注");
            ui.addDashboardInfoCard("点按后才会切换当前操作电脑，并重新读取该电脑的问题证据。");
        }
        for (OperationsFleetOverview.Problem problem : problems) {
            Button button = ui.dashboardButton(problem.profileLabel + "\n" + problem.summary,
                    view -> openOtherComputer(session, problem.hostId));
            button.setMaxLines(2);
            button.setGravity(Gravity.START | Gravity.CENTER_VERTICAL);
            button.setContentDescription(problem.profileLabel + "，" + problem.summary
                    + (OperationsFleetOverview.ACTION_REMOVE.equals(problem.action)
                            ? "，点按移除失效配对" : "，点按" + problem.actionDescription()));
            ui.addDashboardWideAction(button);
        }
        ui.addDashboardSection("当前电脑问题");
    }

    private void openOtherComputer(Session session, String hostId) {
        if (!isCurrent(session)) {
            return;
        }
        OperationsFleetOverview.Problem problem = OperationsFleetOverview.assess(
                preferences.getOperationsProfiles(), System.currentTimeMillis()).findProblem(hostId);
        if (problem == null || hostId.equals(session.binding.hostId)) {
            Toast.makeText(activity, "电脑状态已更新，正在刷新问题队列", Toast.LENGTH_LONG).show();
            refresh();
        } else if (OperationsFleetOverview.ACTION_REMOVE.equals(problem.action)) {
            host.confirmRemoveProfile(problem);
        } else {
            host.openFleetProblem(problem);
        }
    }

    private void openSelfCheck(Session session) {
        if (isCurrent(session)) {
            host.openSelfCheck();
        }
    }

    private void renderDirect(Session session, JSONObject report, boolean reconcile) {
        String hostId = session.binding.hostId;
        long now = System.currentTimeMillis();
        OperationsTriagePresentation.ViewModel fullModel = directModel(preferences, hostId, report, reconcile, now);
        if (OperationsAttentionNotificationReconciliation.shouldClear(preferences.getOperationsWatchState(), fullModel)) {
            OperationsWatchService.dismissAttentionNotification(activity, hostId);
        }
        OperationsTriagePresentation.FocusedViewModel focused = OperationsTriagePresentation.focus(
                fullModel, host.attentionFocus());
        OperationsTriagePresentation.ViewModel model = focused.model;
        badge.applyAuthoritativeDirect(model, now);
        layout.state.setText(model.stateLabel);
        ui.addContent(OperationsTriageContent.create(activity, theme, model, focused.contextMessage,
                (actionId, finding) -> {
                    if (isCurrent(session)) {
                        host.openDirectAction(actionId, finding);
                    }
                },
                (finding, acknowledged) -> acknowledgeDirect(session, finding, acknowledged),
                () -> acknowledgeAllDirect(session, model.pendingFindings, true),
                () -> openSelfCheck(session),
                () -> {
                    if (isCurrent(session)) {
                        host.openLiveMonitor(model.deviceRecoveryAttentionCount());
                    }
                }));
    }

    static OperationsTriagePresentation.ViewModel directModel(AppPreferences preferences, String hostId,
            JSONObject report, boolean reconcile, long now) {
        OperationsTriagePresentation.ViewModel raw = OperationsTriagePresentation.from(
                report, OperationsTimeFormat::shortTime);
        if (reconcile) {
            Map<String, String> revisions = new HashMap<>();
            for (OperationsTriagePresentation.Finding finding : raw.findings) {
                revisions.put(finding.findingId, finding.revision);
            }
            preferences.reconcileOperationsTriageAcknowledgements(hostId, revisions, now);
        }
        return OperationsTriagePresentation.withAcknowledgements(
                raw, (id, revision) -> preferences.isOperationsTriageFindingAcknowledged(hostId, id, revision, now));
    }

    private void renderRelay(Session session, JSONObject report, boolean reconcile) {
        String hostId = session.binding.hostId;
        JSONObject envelope = report.optJSONObject("host");
        long now = System.currentTimeMillis();
        boolean fresh = envelope != null && OperationsRelayPolicy.isHostFresh(envelope.optLong("signedAt", 0L), now);
        JSONObject snapshot = envelope == null ? null : envelope.optJSONObject("snapshot");
        JSONObject monitor = snapshot == null ? null : snapshot.optJSONObject("monitor");
        OperationsRemoteProblemsPresentation.ViewModel fullModel = withRelayAcknowledgements(
                preferences, hostId, OperationsRemoteProblemsPresentation.from(monitor, fresh), reconcile, now);
        if (OperationsAttentionNotificationReconciliation.shouldClear(preferences.getOperationsWatchState(), fullModel)) {
            OperationsWatchService.dismissAttentionNotification(activity, hostId);
        }
        OperationsRemoteProblemsPresentation.FocusedViewModel focused = OperationsRemoteProblemsPresentation.focus(
                fullModel, host.attentionFocus());
        OperationsRemoteProblemsPresentation.ViewModel model = focused.model;
        host.onRelayFreshness(fresh);
        badge.applyRelay(fresh ? OperationsMonitorClassifier.watchState(
                monitor, OperationsWatchHistory.STATE_REMOTE_ONLINE) : OperationsWatchHistory.STATE_REMOTE_WAITING,
                model.snapshotAvailable ? model.pendingIssues.size() : 0);
        layout.state.setText(model.stateLabel);
        ui.addContent(OperationsRemoteProblemsContent.create(activity, theme, model, focused.contextMessage,
                section -> {
                    if (isCurrent(session)) {
                        host.openRelayDetail(section, state.report());
                    }
                },
                (issue, acknowledged) -> acknowledgeRelay(session, issue, acknowledged),
                () -> acknowledgeAllRelay(session, model.pendingIssues, true)));
    }

    static OperationsRemoteProblemsPresentation.ViewModel withRelayAcknowledgements(AppPreferences preferences,
            String hostId, OperationsRemoteProblemsPresentation.ViewModel raw, boolean reconcile, long now) {
        if (!raw.snapshotAvailable) {
            return raw;
        }
        if (reconcile) {
            Map<String, String> revisions = new HashMap<>();
            for (OperationsRemoteProblemsPresentation.Issue issue : raw.issues) {
                revisions.put(issue.findingId, issue.revision);
            }
            preferences.reconcileOperationsRemoteProblemAcknowledgements(hostId, revisions, now);
        }
        return OperationsRemoteProblemsPresentation.withAcknowledgements(
                raw, (id, revision) -> preferences.isOperationsRemoteProblemAcknowledged(hostId, id, revision, now));
    }

    private void acknowledgeDirect(Session session, OperationsTriagePresentation.Finding finding, boolean acknowledged) {
        if (finding == null || !isCurrent(session)) {
            return;
        }
        preferences.saveOperationsTriageFindingAcknowledged(session.binding.hostId,
                finding.findingId, finding.revision, acknowledged, System.currentTimeMillis());
        render(false);
        showFeedback(acknowledged ? "已在此手机复核；电脑状态未改变，新证据会自动重新出现" : "已恢复为待复核", null);
    }

    private void acknowledgeRelay(
            Session session, OperationsRemoteProblemsPresentation.Issue issue, boolean acknowledged) {
        if (issue == null || !isCurrent(session)) {
            return;
        }
        preferences.saveOperationsRemoteProblemAcknowledged(session.binding.hostId,
                issue.findingId, issue.revision, acknowledged, System.currentTimeMillis());
        render(false);
        showFeedback(acknowledged ? "已在此手机复核签名摘要；电脑状态未改变，新证据会自动重新出现" : "已恢复为待复核", null);
    }

    private void acknowledgeAllDirect(
            Session session, List<OperationsTriagePresentation.Finding> findings, boolean acknowledged) {
        Map<String, String> revisions = new LinkedHashMap<>();
        for (OperationsTriagePresentation.Finding finding : findings) {
            if (finding != null) {
                revisions.put(finding.findingId, finding.revision);
            }
        }
        acknowledgeAll(session, revisions, acknowledged);
    }

    private void acknowledgeAllRelay(
            Session session, List<OperationsRemoteProblemsPresentation.Issue> issues, boolean acknowledged) {
        Map<String, String> revisions = new LinkedHashMap<>();
        for (OperationsRemoteProblemsPresentation.Issue issue : issues) {
            if (issue != null) {
                revisions.put(issue.findingId, issue.revision);
            }
        }
        acknowledgeAll(session, revisions, acknowledged);
    }

    private void acknowledgeAll(Session session, Map<String, String> revisions, boolean acknowledged) {
        if (revisions.isEmpty() || (acknowledged ? !isCurrent(session) : !targetIsRetained(session))) {
            return;
        }
        String hostId = session.binding.hostId;
        long now = System.currentTimeMillis();
        if (session.relay) {
            preferences.saveOperationsRemoteProblemsAcknowledged(hostId, revisions, acknowledged, now);
        } else {
            preferences.saveOperationsTriageFindingsAcknowledged(hostId, revisions, acknowledged, now);
        }
        if (isCurrent(session)) {
            render(false);
        }
        String message = acknowledged
                ? "已复核 " + revisions.size() + (session.relay ? " 项电脑签名问题；电脑状态未改变" : " 项；电脑状态未改变")
                : "已撤销 " + revisions.size() + " 项批量复核";
        showFeedback(message, acknowledged ? () -> acknowledgeAll(session, revisions, false) : null);
    }

    private void showFeedback(String message, Runnable undo) {
        Snackbar snackbar = Snackbar.make(layout.snackbarHost, message, Snackbar.LENGTH_LONG);
        if (undo != null) {
            snackbar.setAction("撤销", view -> undo.run());
        }
        snackbar.show();
    }

    private boolean isCurrent(Session session) {
        return session != null && current == session && !activity.isFinishing() && !activity.isDestroyed()
                && host.isVisible(session.relay) && targetIsActive(session);
    }

    private boolean targetIsActive(Session session) {
        return preferences.isActiveOperationsPairing(session.binding.hostId, session.binding.revision);
    }

    private boolean targetIsRetained(Session session) {
        return session.binding.revision.equals(preferences.getOperationsPairingRevision(session.binding.hostId));
    }

    private void cancelRefreshWork() {
        if (refreshWork != null) {
            refreshWork.cancel(true);
            refreshWork = null;
        }
        dismissFailureFeedback();
    }

    private void dismissFailureFeedback() {
        if (failureFeedback != null) {
            failureFeedback.dismiss();
            failureFeedback = null;
        }
    }

    void leave() {
        current = null;
        state.leave();
        cancelRefreshWork();
        statusView = null;
        fleetCheck = null;
        selfCheck = null;
    }

    void close() {
        leave();
        worker.shutdownNow();
    }

    private int dp(int value) {
        return Math.round(value * activity.getResources().getDisplayMetrics().density);
    }

    interface Host {
        boolean isVisible(boolean relay);
        boolean isFleetCheckInFlight();
        String attentionFocus();
        void onRefreshStateChanged();
        void onRelayEvidence(JSONObject report);
        void onRelayFreshness(boolean fresh);
        void openSelfCheck();
        void refreshFleet();
        void openFleetProblem(OperationsFleetOverview.Problem problem);
        void confirmRemoveProfile(OperationsFleetOverview.Problem problem);
        void openDirectAction(String actionId, OperationsTriagePresentation.Finding finding);
        void openRelayDetail(String section, JSONObject report);
        void openLiveMonitor(int recoveryCount);
    }

    private static final class Session {
        final OperationsForegroundConnectionController.Binding binding;
        final boolean relay;

        Session(OperationsForegroundConnectionController.Binding binding, boolean relay) {
            this.binding = binding;
            this.relay = relay;
        }
    }
}
