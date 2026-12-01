package com.colorvision.xcviewer;

import android.os.Handler;
import android.os.Looper;

import org.json.JSONObject;

import java.util.concurrent.Executor;

/** Owns one foreground direct-monitor session and its bounded in-memory trend. */
final class OperationsLiveMonitorController implements OperationsLiveMonitorControlsContent.Handler {
    private static final long REFRESH_INTERVAL_MILLISECONDS = 10_000L;

    private final AppPreferences preferences;
    private final Executor worker;
    private final AlertSource alertSource;
    private final Runnable reconnect;
    private final ReportShare reportShare;
    private final Handler main = new Handler(Looper.getMainLooper());
    private final Runnable scheduledRefresh = () -> refresh(false);
    private final OperationsLiveMonitorTrend trend = new OperationsLiveMonitorTrend();

    private OperationsLiveMonitorView view;
    private OperationsApiClient direct;
    private String hostId;
    private String pairingRevision;
    private int generation;
    private boolean resumed;
    private boolean autoRefresh;
    private boolean refreshing;
    private boolean cancelAvailable;
    private boolean cancelling;
    private JSONObject latestSnapshot;

    OperationsLiveMonitorController(AppPreferences preferences, Executor worker,
            AlertSource alertSource, Runnable reconnect, ReportShare reportShare) {
        this.preferences = preferences;
        this.worker = worker;
        this.alertSource = alertSource;
        this.reconnect = reconnect;
        this.reportShare = reportShare;
    }

    void open(OperationsLiveMonitorView page, OperationsApiClient client,
            String hostId, String pairingRevision, int deviceAttentionBaseline) {
        leave();
        view = page;
        direct = client;
        this.hostId = hostId;
        this.pairingRevision = pairingRevision;
        autoRefresh = true;
        trend.trackDeviceRecovery(deviceAttentionBaseline);
        if (!hasCurrentTarget()) {
            return;
        }
        view.open(deviceAttentionBaseline);
        render();
        refresh(true);
    }

    void onPause() {
        resumed = false;
        main.removeCallbacks(scheduledRefresh);
    }

    void onResume() {
        resumed = true;
        if (hasCurrentTarget() && autoRefresh && !cancelling) {
            scheduleRefresh(0L);
        }
    }

    void leave() {
        generation++;
        view = null;
        direct = null;
        hostId = null;
        pairingRevision = null;
        autoRefresh = false;
        refreshing = false;
        cancelAvailable = false;
        cancelling = false;
        latestSnapshot = null;
        trend.reset();
        main.removeCallbacks(scheduledRefresh);
    }

    boolean isVisible() {
        return view != null;
    }

    boolean hasChangedTarget() {
        return isVisible() && !preferences.isActiveOperationsPairing(hostId, pairingRevision);
    }

    boolean canCancel() {
        return cancelAvailable;
    }

    boolean isCancelling() {
        return cancelling;
    }

    int beginCancellation() {
        main.removeCallbacks(scheduledRefresh);
        cancelling = true;
        if (isVisible()) {
            render();
        }
        return generation;
    }

    boolean finishCancellation(int requestGeneration) {
        if (requestGeneration != generation) {
            return false;
        }
        cancelAvailable = false;
        cancelling = false;
        if (isVisible()) {
            render();
        }
        return true;
    }

    @Override
    public void onAutoRefreshChanged(boolean enabled) {
        if (!hasCurrentTarget() || autoRefresh == enabled || cancelling) {
            return;
        }
        autoRefresh = enabled;
        main.removeCallbacks(scheduledRefresh);
        view.showAutoRefreshChanged(enabled, presentation().overview);
        render();
        if (enabled) {
            refresh(true);
        }
    }

    @Override
    public void onRefresh() {
        refresh(true);
    }

    void refresh(boolean showBusy) {
        if (!hasCurrentTarget() || refreshing || cancelling) {
            return;
        }
        refreshing = true;
        final int requestGeneration = generation;
        final OperationsApiClient requestClient = direct;
        final boolean firstSample = trend.size() == 0;
        main.removeCallbacks(scheduledRefresh);
        render();
        if (showBusy) {
            view.showRefreshing(firstSample);
        }
        worker.execute(() -> read(requestGeneration, requestClient, firstSample));
    }

    private void read(int requestGeneration, OperationsApiClient requestClient, boolean firstSample) {
        try {
            JSONObject response = requestClient.get("/ops/v1/monitor");
            JSONObject snapshot = response.optJSONObject("data");
            if (snapshot == null) {
                throw new IllegalStateException("incomplete_live_monitor_response");
            }
            alertSource.enrich(snapshot, firstSample, requestClient);
            main.post(() -> applySnapshot(requestGeneration, snapshot));
        } catch (Exception failure) {
            main.post(() -> applyFailure(requestGeneration, failure));
        }
    }

    private void applySnapshot(int requestGeneration, JSONObject snapshot) {
        if (requestGeneration != generation || !hasCurrentTarget()) {
            return;
        }
        refreshing = false;
        latestSnapshot = snapshot;
        trend.add(OperationsLiveMonitorPresentation.sampleFromSnapshot(
                System.currentTimeMillis(), snapshot));
        JSONObject flow = snapshot.optJSONObject("flow");
        cancelAvailable = flow != null
                && flow.optBoolean("isActive", false)
                && flow.optBoolean("cancelAvailable", false);
        if (!cancelling) {
            view.showSnapshot(OperationsLiveMonitorPresentation.latestState(snapshot, trend.summarize()),
                    presentation().overview);
        }
        render();
        scheduleRefresh();
    }

    private void applyFailure(int requestGeneration, Exception failure) {
        if (requestGeneration != generation || !hasCurrentTarget()) {
            return;
        }
        refreshing = false;
        if (!cancelling) {
            view.showError(failure, autoRefresh);
        }
        render();
        scheduleRefresh();
    }

    private boolean hasCurrentTarget() {
        if (view == null || view.isClosing()) {
            return false;
        }
        if (!hasChangedTarget()) {
            return true;
        }
        leave();
        reconnect.run();
        return false;
    }

    void scheduleRefresh() {
        scheduleRefresh(REFRESH_INTERVAL_MILLISECONDS);
    }

    private void scheduleRefresh(long delayMilliseconds) {
        main.removeCallbacks(scheduledRefresh);
        if (resumed && isVisible() && autoRefresh && !cancelling && !view.isClosing()) {
            main.postDelayed(scheduledRefresh, delayMilliseconds);
        }
    }

    private OperationsLiveMonitorPresentation.ViewModel presentation() {
        String capturedAt = latestSnapshot == null
                ? "" : OperationsTimeFormat.shortTime(latestSnapshot.optString("capturedAt", ""));
        return OperationsLiveMonitorPresentation.from(
                latestSnapshot, trend.summarize(), autoRefresh, capturedAt);
    }

    private void render() {
        OperationsLiveMonitorControlsPresentation.ViewModel controls =
                OperationsLiveMonitorControlsPresentation.from(autoRefresh, refreshing, cancelling);
        view.render(controls, latestSnapshot == null ? null : presentation(), cancelAvailable,
                cancelling, trend.size() >= 2, this, this::shareTrend);
    }

    private void shareTrend() {
        if (!hasCurrentTarget()) {
            return;
        }
        OperationsLiveMonitorTrend.Summary summary = trend.summarize();
        if (summary.sampleCount < 2) {
            view.showInsufficientSamples();
            return;
        }
        reportShare.share(OperationsLiveMonitorPresentation.SHARE_SUBJECT,
                OperationsLiveMonitorPresentation.shareReport(latestSnapshot, summary));
    }

    interface AlertSource {
        void enrich(JSONObject snapshot, boolean allowDetailFallback, OperationsApiClient requestClient);
    }

    interface ReportShare {
        void share(String subject, String report);
    }
}
