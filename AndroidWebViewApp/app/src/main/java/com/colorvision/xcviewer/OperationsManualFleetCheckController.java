package com.colorvision.xcviewer;

import android.app.Activity;
import android.widget.Toast;

import java.util.ArrayList;
import java.util.List;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.concurrent.atomic.AtomicInteger;

/** Runs a user-started, read-only sweep of the paired computers. */
final class OperationsManualFleetCheckController {
    private static final int CONNECT_TIMEOUT_MILLISECONDS = 3_500;
    private static final int READ_TIMEOUT_MILLISECONDS = 5_000;

    private final Activity activity;
    private final AppPreferences preferences;
    private final Host host;
    private final ExecutorService worker = Executors.newFixedThreadPool(3);
    private Sweep current;

    OperationsManualFleetCheckController(Activity activity, AppPreferences preferences, Host host) {
        this.activity = activity;
        this.preferences = preferences;
        this.host = host;
    }

    boolean isRunning() {
        return current != null;
    }

    void start(String returnDestination) {
        if (isRunning()) {
            Toast.makeText(activity, "电脑巡检正在进行", Toast.LENGTH_SHORT).show();
            return;
        }
        List<OperationsProfileRegistry.Profile> targets = new ArrayList<>();
        for (OperationsProfileRegistry.Profile profile : preferences.getOperationsProfiles()) {
            if (!profile.revoked) {
                targets.add(profile);
            }
        }
        if (targets.isEmpty()) {
            Toast.makeText(activity, "没有可巡检的配对电脑", Toast.LENGTH_LONG).show();
            return;
        }
        Sweep sweep = new Sweep(returnDestination, preferences.getOperationsHostId(), targets.size());
        current = sweep;
        host.showSweep(sweep.total);
        String deviceId = preferences.getOrCreateDeviceId();
        for (OperationsProfileRegistry.Profile profile : targets) {
            worker.execute(() -> check(sweep, profile, deviceId));
        }
    }

    private void check(Sweep sweep, OperationsProfileRegistry.Profile profile, String deviceId) {
        OperationsProfileMonitorProbe.Result result = OperationsProfileMonitorProbe.check(
                profile, deviceId, CONNECT_TIMEOUT_MILLISECONDS, READ_TIMEOUT_MILLISECONDS, System.currentTimeMillis());
        if (Thread.currentThread().isInterrupted()) {
            return;
        }
        preferences.recordOperationsManualFleetCheck(
                profile.hostId, profile.pairingRevision, result, System.currentTimeMillis());
        if (result.revoked && preferences.markOperationsProfileRevoked(profile.hostId, profile.pairingRevision)) {
            host.clearRemoteSnapshotSecrets(profile.hostId);
        }
        sweep.finished.incrementAndGet();
        activity.runOnUiThread(() -> applyProgress(sweep));
    }

    private void applyProgress(Sweep sweep) {
        if (current != sweep || activity.isFinishing() || activity.isDestroyed()) {
            return;
        }
        int finished = sweep.finished.get();
        host.showProgress(sweep.returnDestination, finished, sweep.total);
        if (finished == sweep.total) {
            current = null;
            OperationsFleetCheckCompletionPolicy.Decision completion = OperationsFleetCheckCompletionPolicy.decide(
                    sweep.returnDestination, sweep.activeHostBefore, preferences.getOperationsHostId());
            OperationsFleetOverview.Assessment fleet = OperationsFleetOverview.assess(
                    preferences.getOperationsProfiles(), System.currentTimeMillis());
            Toast.makeText(activity, "巡检完成：" + fleet.summary, Toast.LENGTH_LONG).show();
            host.onFinished(sweep.returnDestination, completion);
        }
    }

    void close() {
        current = null;
        worker.shutdownNow();
    }

    interface Host {
        void showSweep(int total);
        void showProgress(String returnDestination, int completed, int total);
        void clearRemoteSnapshotSecrets(String hostId);
        void onFinished(String returnDestination, OperationsFleetCheckCompletionPolicy.Decision completion);
    }

    private static final class Sweep {
        final String returnDestination;
        final String activeHostBefore;
        final int total;
        final AtomicInteger finished = new AtomicInteger();

        Sweep(String returnDestination, String activeHostBefore, int total) {
            this.returnDestination = returnDestination;
            this.activeHostBefore = activeHostBefore;
            this.total = total;
        }
    }
}
