package com.colorvision.xcviewer;

import android.content.Context;
import android.os.Handler;
import android.os.Looper;

import org.json.JSONObject;

import java.util.concurrent.Executor;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.concurrent.Future;

/** Owns foreground connection reads, their pairing binding, and the routes waiting on them. */
final class OperationsForegroundConnectionController {
    private static final String SNAPSHOT_PATH = "/ops/v1/snapshot";
    private static final long HEARTBEAT_MILLISECONDS = 30_000L;

    private final Context context;
    private final AppPreferences preferences;
    private final Executor ui;
    private final Host host;
    private final Runnable heartbeat;
    private final Handler handler = new Handler(Looper.getMainLooper());
    private final ExecutorService worker = Executors.newFixedThreadPool(2);
    private volatile Binding binding;
    private ForegroundAttempt foreground;
    private PageAttempt pageRead;
    private boolean ready;
    private boolean reopenOnResume;
    private String requestedDestination = "";
    private String restoredDestination = "";

    OperationsForegroundConnectionController(Context context, AppPreferences preferences,
            Executor ui, Runnable heartbeat, Host host) {
        this.context = context.getApplicationContext();
        this.preferences = preferences;
        this.ui = ui;
        this.heartbeat = heartbeat;
        this.host = host;
    }

    void bind(OperationsProfileRegistry.Profile profile) throws Exception {
        if (profile == null || profile.revoked) {
            throw new IllegalStateException("operations_profile_unavailable");
        }
        Binding current = binding;
        if (current != null && current.hostId.equals(profile.hostId)
                && current.revision.equals(profile.pairingRevision)) {
            return;
        }
        OperationsDeviceIdentity identity = new OperationsDeviceIdentity(profile.hostId);
        String deviceId = preferences.getOrCreateDeviceId();
        OperationsApiClient direct = new OperationsApiClient(
                profile.endpoint, profile.certificatePin, deviceId, identity);
        OperationsRelayApiClient relay = new OperationsRelayApiClient(
                profile.hostId, deviceId, profile.certificatePin, identity);
        binding = new Binding(profile.hostId, profile.pairingRevision, profile.endpoint, direct, relay);
        ready = false;
        host.onBindingChanged();
    }

    Binding binding() {
        return binding;
    }

    OperationsApiClient direct() {
        Binding current = binding;
        return current == null ? null : current.direct;
    }

    OperationsRelayApiClient relay() {
        Binding current = binding;
        return current == null ? null : current.relay;
    }

    String hostId() {
        Binding current = binding;
        return current == null ? "" : current.hostId;
    }

    String pairingRevision() {
        Binding current = binding;
        return current == null ? null : current.revision;
    }

    boolean hasChangedTarget() {
        Binding current = binding;
        return current != null && !preferences.isActiveOperationsPairing(current.hostId, current.revision);
    }

    boolean isReady() {
        return ready;
    }

    void setReady(boolean ready) {
        this.ready = ready;
    }

    boolean hasForegroundAttempt() {
        return foreground != null;
    }

    void open(boolean opening, boolean readApplication) {
        OperationsProfileRegistry.Profile target = preferences.activeOperationsProfile();
        if (target == null || target.revoked) {
            host.onForegroundStopped();
            host.onProfileUnavailable(target);
            return;
        }
        try {
            bind(target);
        } catch (Exception ex) {
            host.onForegroundStopped();
            host.onProbeFailed(ex, ex);
            return;
        }
        ForegroundAttempt attempt = new ForegroundAttempt(target, binding, opening, readApplication);
        foreground = attempt;
        attempt.work = worker.submit(() -> {
            OperationsDirectMonitorRead monitor = new OperationsDirectMonitorRead(attempt.binding.direct::get);
            OperationsConnectionProbe.Result result = OperationsConnectionProbe.run(
                    OperationsConnectionPreference.prefersRelay(target.connectionPreference),
                    readApplication ? () -> attempt.binding.direct.get(SNAPSHOT_PATH) : monitor,
                    attempt.binding.relay::getSnapshot, System::currentTimeMillis);
            boolean hasApplicationResponse = readApplication || !monitor.hasMonitor();
            ui.execute(() -> finishForeground(attempt, result, hasApplicationResponse));
        });
    }

    private void finishForeground(ForegroundAttempt attempt, OperationsConnectionProbe.Result result,
            boolean hasApplicationResponse) {
        if (foreground != attempt || !host.canDeliver()) {
            return;
        }
        foreground = null;
        host.onForegroundStopped();
        if (!isCurrent(attempt.target, attempt.binding)) {
            host.onPairingChanged();
            return;
        }
        switch (result.channel) {
            case DIRECT:
                ready = true;
                host.onDirect(result.directResponse, attempt.readApplication, hasApplicationResponse);
                break;
            case RELAY_FRESH:
            case RELAY_STALE:
                ready = true;
                host.onRelay(result.relayResponse, attempt.opening);
                break;
            case REVOKED:
                ready = false;
                host.onRevoked(attempt.target);
                break;
            case UNAVAILABLE:
                ready = false;
                host.onProbeFailed(result.directFailure, result.relayFailure);
                break;
        }
    }

    void readOverview(boolean relayPreferred, PageListener<OperationsConnectionOverviewProbe.Result> listener) {
        readPage(current -> OperationsConnectionOverviewProbe.run(relayPreferred, System.currentTimeMillis(),
                () -> current.direct.get(SNAPSHOT_PATH), current.relay::getSnapshot), listener);
    }

    void readSelfCheck(PageListener<OperationsConnectionCheck.Result> listener) {
        readPage(current -> OperationsConnectionCheck.run(context, current.endpoint, current.direct), listener);
    }

    private <T> void readPage(PageRead<T> read, PageListener<T> listener) {
        cancelPageRead();
        OperationsProfileRegistry.Profile target = preferences.activeOperationsProfile();
        try {
            bind(target);
        } catch (Exception ex) {
            listener.failed(ex);
            return;
        }
        PageAttempt attempt = new PageAttempt(target, binding);
        pageRead = attempt;
        attempt.work = worker.submit(() -> {
            try {
                T result = read.read(attempt.binding);
                ui.execute(() -> finishPage(attempt, result, null, listener));
            } catch (Exception ex) {
                ui.execute(() -> finishPage(attempt, null, ex, listener));
            }
        });
    }

    private <T> void finishPage(PageAttempt attempt, T result, Exception error, PageListener<T> listener) {
        if (pageRead != attempt || !host.canDeliver()) {
            return;
        }
        pageRead = null;
        if (!isCurrent(attempt.target, attempt.binding)) {
            listener.pairingChanged();
        } else if (error != null) {
            listener.failed(error);
        } else {
            listener.completed(attempt.target, result);
        }
    }

    private boolean isCurrent(OperationsProfileRegistry.Profile target, Binding expected) {
        return binding == expected && preferences.isActiveOperationsPairing(target.hostId, target.pairingRevision);
    }

    void cancelPageRead() {
        if (pageRead != null) {
            pageRead.work.cancel(true);
            pageRead = null;
        }
    }

    void cancelForeground() {
        if (foreground != null) {
            foreground.work.cancel(true);
            foreground = null;
        }
        host.onForegroundStopped();
    }

    boolean navigate(boolean leavingRecovery) {
        boolean interrupted = foreground != null || leavingRecovery;
        if (interrupted) {
            cancelForeground();
            requestedDestination = "";
            restoredDestination = "";
        }
        cancelPageRead();
        reopenOnResume = false;
        return interrupted;
    }

    void prepareOpen() {
        cancelForeground();
        cancelPageRead();
        reopenOnResume = false;
        ready = false;
    }

    void scheduleHeartbeat(boolean enabled) {
        cancelHeartbeat();
        if (enabled) {
            handler.postDelayed(heartbeat, HEARTBEAT_MILLISECONDS);
        }
    }

    void cancelHeartbeat() {
        handler.removeCallbacks(heartbeat);
    }

    void onPause() {
        reopenOnResume = foreground != null && foreground.opening;
        cancelForeground();
        cancelHeartbeat();
    }

    boolean shouldReopenOnResume() {
        return reopenOnResume;
    }

    void resetBinding() {
        cancelForeground();
        cancelPageRead();
        cancelHeartbeat();
        ready = false;
        binding = null;
        host.onBindingChanged();
    }

    void close() {
        cancelForeground();
        cancelPageRead();
        cancelHeartbeat();
        worker.shutdownNow();
    }

    String requestedDestination() {
        return requestedDestination;
    }

    void requestDestination(String destination) {
        requestedDestination = destination;
    }

    String restoredDestination() {
        return restoredDestination;
    }

    void restoreDestination(String destination) {
        restoredDestination = destination;
    }

    void restoreDestinations(String savedRequest, String savedVisibleDestination) {
        if (requestedDestination.isEmpty()) {
            requestedDestination = savedRequest;
        }
        if (requestedDestination.isEmpty() && OperationsDestinationState.shouldRestore(savedVisibleDestination)) {
            restoredDestination = savedVisibleDestination;
        }
    }

    String consumeRestoredDestination() {
        String destination = restoredDestination;
        restoredDestination = "";
        return destination;
    }

    String destinationForSave() {
        return requestedDestination.isEmpty() ? restoredDestination : requestedDestination;
    }

    interface Host {
        boolean canDeliver();
        void onBindingChanged();
        void onForegroundStopped();
        void onProfileUnavailable(OperationsProfileRegistry.Profile profile);
        void onPairingChanged();
        void onDirect(JSONObject response, boolean readApplication, boolean hasApplicationResponse);
        void onRelay(JSONObject response, boolean opening);
        void onRevoked(OperationsProfileRegistry.Profile profile);
        void onProbeFailed(Exception directFailure, Exception relayFailure);
    }

    interface PageListener<T> {
        void completed(OperationsProfileRegistry.Profile target, T result);
        void failed(Exception error);
        void pairingChanged();
    }

    private interface PageRead<T> {
        T read(Binding binding) throws Exception;
    }

    static final class Binding {
        final String hostId;
        final String revision;
        final String endpoint;
        final OperationsApiClient direct;
        final OperationsRelayApiClient relay;

        Binding(String hostId, String revision, String endpoint,
                OperationsApiClient direct, OperationsRelayApiClient relay) {
            this.hostId = hostId;
            this.revision = revision;
            this.endpoint = endpoint;
            this.direct = direct;
            this.relay = relay;
        }
    }

    private static final class ForegroundAttempt {
        final OperationsProfileRegistry.Profile target;
        final Binding binding;
        final boolean opening;
        final boolean readApplication;
        Future<?> work;

        ForegroundAttempt(OperationsProfileRegistry.Profile target, Binding binding,
                boolean opening, boolean readApplication) {
            this.target = target;
            this.binding = binding;
            this.opening = opening;
            this.readApplication = readApplication;
        }
    }

    private static final class PageAttempt {
        final OperationsProfileRegistry.Profile target;
        final Binding binding;
        Future<?> work;

        PageAttempt(OperationsProfileRegistry.Profile target, Binding binding) {
            this.target = target;
            this.binding = binding;
        }
    }
}
