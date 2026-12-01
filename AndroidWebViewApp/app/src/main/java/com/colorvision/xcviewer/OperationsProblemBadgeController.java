package com.colorvision.xcviewer;

import android.app.Activity;

import com.google.android.material.navigation.NavigationBarView;

import org.json.JSONObject;

import java.util.concurrent.ExecutorService;
import java.util.concurrent.Future;

/** Combines current-computer evidence and fleet status for the Problems tab. */
final class OperationsProblemBadgeController {
    private final Activity activity;
    private final AppPreferences preferences;
    private final ExecutorService worker;
    private final Host host;
    private NavigationBarView navigation;
    private String watchState = "";
    private int issueCount;
    private boolean authoritative;
    private String authoritativeMonitorRevision = "";
    private String latestMonitorRevision = "";
    private long lastAttempt;
    private Read current;

    OperationsProblemBadgeController(Activity activity, AppPreferences preferences, ExecutorService worker, Host host) {
        this.activity = activity;
        this.preferences = preferences;
        this.worker = worker;
        this.host = host;
    }

    void attach(NavigationBarView navigation) {
        this.navigation = navigation;
        refresh();
    }

    void refresh() {
        String activeHostId = preferences.getOperationsHostId();
        int otherProblems = OperationsFleetOverview.assess(
                preferences.getOperationsProfiles(), System.currentTimeMillis())
                .problemsExcluding(activeHostId).size();
        OperationsProblemBadgeRenderer.render(navigation, OperationsShellNavigationView.NAV_PROBLEMS,
                OperationsProblemBadgePresentation.create(preferences.getOperationsProfileCount() > 0,
                        watchState.isEmpty() ? preferences.getOperationsWatchState() : watchState,
                        issueCount, otherProblems));
    }

    void observeMonitor(JSONObject monitor, boolean relay, boolean fresh) {
        if (relay && !fresh) {
            applyRelay(OperationsWatchHistory.STATE_REMOTE_WAITING, 0);
            return;
        }
        watchState = OperationsMonitorClassifier.watchState(monitor,
                relay ? OperationsWatchHistory.STATE_REMOTE_ONLINE : OperationsWatchHistory.STATE_ONLINE);
        if (monitor == null) {
            issueCount = 0;
            if (!relay) {
                authoritative = false;
                latestMonitorRevision = "";
            }
        } else {
            OperationsRemoteProblemsPresentation.ViewModel model = OperationsRemoteProblemsPresentation.from(monitor, true);
            if (relay) {
                issueCount = OperationsProblemCenterController.withRelayAcknowledgements(
                        preferences, preferences.getOperationsHostId(), model, false, System.currentTimeMillis())
                        .pendingIssues.size();
            } else {
                applyDirectMonitor(monitor, model.issues.size());
            }
        }
        refresh();
    }

    private void applyDirectMonitor(JSONObject monitor, int provisionalCount) {
        latestMonitorRevision = OperationsMonitorProblemRevision.monitorRevision(monitor);
        if (authoritative && authoritativeMonitorRevision.isEmpty()) {
            authoritativeMonitorRevision = latestMonitorRevision;
        }
        if (!authoritative) {
            issueCount = provisionalCount;
        }
        requestDirectReport();
    }

    private void requestDirectReport() {
        long now = System.currentTimeMillis();
        if (!OperationsDirectProblemBadgeRefreshPolicy.shouldRefresh(
                host.isRelay(), current != null, host.isProblemCenterRefreshing(),
                authoritative, authoritativeMonitorRevision, latestMonitorRevision, lastAttempt, now)) {
            return;
        }
        OperationsForegroundConnectionController.Binding binding = host.binding();
        if (binding == null || !isActive(binding)) {
            return;
        }
        Read request = new Read(binding, latestMonitorRevision);
        current = request;
        lastAttempt = now;
        request.work = worker.submit(() -> {
            try {
                JSONObject report = OperationsProblemCenterController.readDirectReport(binding.direct);
                activity.runOnUiThread(() -> finish(request, report));
            } catch (Exception ignored) {
                activity.runOnUiThread(() -> finish(request, null));
            }
        });
    }

    private void finish(Read request, JSONObject report) {
        if (current != request) {
            return;
        }
        current = null;
        if (report == null || host.isRelay() || host.binding() != request.binding || !isActive(request.binding)
                || activity.isFinishing() || activity.isDestroyed()) {
            return;
        }
        OperationsTriagePresentation.ViewModel model = OperationsProblemCenterController.directModel(
                preferences, request.binding.hostId, report, false, System.currentTimeMillis());
        authoritative = true;
        authoritativeMonitorRevision = request.monitorRevision;
        issueCount = model.pendingFindings.size();
        watchState = model.watchState();
        refresh();
    }

    void applyRelay(String state, int count) {
        watchState = state;
        issueCount = count;
        refresh();
    }

    void applyAuthoritativeDirect(OperationsTriagePresentation.ViewModel model, long now) {
        cancelDirectRead(false);
        issueCount = model.pendingFindings.size();
        watchState = model.watchState();
        authoritative = true;
        authoritativeMonitorRevision = latestMonitorRevision;
        lastAttempt = now;
        refresh();
    }

    void cancelDirectRead(boolean clearAuthoritativeCount) {
        if (current != null) {
            current.work.cancel(true);
            current = null;
            lastAttempt = 0L;
        }
        if (clearAuthoritativeCount) {
            authoritative = false;
            lastAttempt = 0L;
            authoritativeMonitorRevision = "";
            latestMonitorRevision = "";
        }
    }

    void reset() {
        cancelDirectRead(true);
        watchState = "";
        issueCount = 0;
        refresh();
    }

    void close() {
        cancelDirectRead(true);
        navigation = null;
    }

    private boolean isActive(OperationsForegroundConnectionController.Binding binding) {
        return preferences.isActiveOperationsPairing(binding.hostId, binding.revision);
    }

    interface Host {
        OperationsForegroundConnectionController.Binding binding();
        boolean isRelay();
        boolean isProblemCenterRefreshing();
    }

    private static final class Read {
        final OperationsForegroundConnectionController.Binding binding;
        final String monitorRevision;
        Future<?> work;

        Read(OperationsForegroundConnectionController.Binding binding, String monitorRevision) {
            this.binding = binding;
            this.monitorRevision = monitorRevision;
        }
    }
}
