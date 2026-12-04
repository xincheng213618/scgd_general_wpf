package com.colorvision.xcviewer;

import android.app.Activity;
import android.content.Intent;
import android.os.Handler;
import android.os.Looper;
import android.widget.Toast;

/** Resolves the active operation computer and routes requests tied to that computer. */
final class OperationsTargetCoordinator {
    static final String EXTRA_OPEN_DESTINATION = "operations_open_destination";
    static final String EXTRA_SELECT_HOST_ID = "operations_select_host_id";
    static final String EXTRA_ATTENTION_FOCUS = "operations_attention_focus";
    static final String EXTRA_RETURN_TO_SETTINGS = "operations_return_to_settings";

    private final Activity activity;
    private final AppPreferences preferences;
    private final OperationsForegroundConnectionController connection;
    private final OperationsShellNavigator navigator;
    private final Host host;
    private final Handler main = new Handler(Looper.getMainLooper());
    private final Runnable onProfilesChanged = this::reconcile;
    private Runnable stopObserving;
    private String attentionFocus = "";

    OperationsTargetCoordinator(Activity activity, AppPreferences preferences,
            OperationsForegroundConnectionController connection, OperationsShellNavigator navigator, Host host) {
        this.activity = activity;
        this.preferences = preferences;
        this.connection = connection;
        this.navigator = navigator;
        this.host = host;
    }

    IntentRequest accept(Intent intent) {
        if (intent == null) {
            return new IntentRequest(false, false, false);
        }
        String requestedHost = intent.getStringExtra(EXTRA_SELECT_HOST_ID);
        String destination = requestedDestination(intent.getStringExtra(EXTRA_OPEN_DESTINATION));
        boolean returnToSettings = intent.getBooleanExtra(EXTRA_RETURN_TO_SETTINGS, false);
        String requestedFocus = OperationsAttentionFocus.normalize(intent.getStringExtra(EXTRA_ATTENTION_FOCUS));
        intent.removeExtra(EXTRA_OPEN_DESTINATION);
        intent.removeExtra(EXTRA_SELECT_HOST_ID);
        intent.removeExtra(EXTRA_ATTENTION_FOCUS);
        intent.removeExtra(EXTRA_RETURN_TO_SETTINGS);
        AppPreferences.TargetSelection selection = requestedHost == null
                ? AppPreferences.TargetSelection.UNCHANGED
                : preferences.selectOperationsTarget(requestedHost, null);
        if (selection == AppPreferences.TargetSelection.UNAVAILABLE) {
            message("这台电脑的配对资料不可用", Toast.LENGTH_LONG);
            return new IntentRequest(false, false, true);
        }
        boolean targetChanged = selection == AppPreferences.TargetSelection.CHANGED;
        String previousFocus = attentionFocus;
        if (!destination.isEmpty()) {
            connection.requestDestination(destination);
            if (OperationsDestinationState.TRIAGE.equals(destination)) {
                attentionFocus = requestedFocus;
            }
            navigator.setConnectionsParent(returnToSettings && OperationsDestinationState.CONNECTIONS.equals(destination)
                    ? OperationsDestinationState.SETTINGS : OperationsDestinationState.OVERVIEW);
        }
        return new IntentRequest(targetChanged, !previousFocus.equals(attentionFocus), false);
    }

    private static String requestedDestination(String requested) {
        if (OperationsDestinationState.TOOLS.equals(requested) || OperationsDestinationState.OVERVIEW.equals(requested)
                || OperationsDestinationState.SETTINGS.equals(requested) || OperationsDestinationState.CONNECTIONS.equals(requested)
                || OperationsDestinationState.PAIRING.equals(requested)) {
            return requested;
        }
        return OperationsWatchPolicy.normalizeDestination(requested);
    }

    void prepareRuntimeRequest(IntentRequest request) {
        if (request.targetChanged) {
            host.resetBinding();
            OperationsWatchService.restartForProfileChange(activity);
        }
    }

    void openRuntimeRequest(IntentRequest request) {
        if (request.targetUnavailable) {
            return;
        }
        String destination = connection.requestedDestination();
        if (OperationsDestinationState.PAIRING.equals(destination)) {
            connection.requestDestination("");
            host.openPendingPairing(false, 0L);
        } else if (OperationsDestinationState.SETTINGS.equals(destination)) {
            connection.requestDestination("");
            host.openSettings();
        } else if (request.targetChanged) {
            host.openConnection();
        } else if (preferences.hasOperationsProfile() && !destination.isEmpty()) {
            if (!connection.isReady() || !isCurrent(connection.binding())) {
                if (!navigator.openRequestedRecovery() && !connection.hasForegroundAttempt()) {
                    host.openConnection();
                }
            } else {
                if (OperationsDestinationState.TRIAGE.equals(destination) && request.focusChanged) {
                    host.onAttentionFocusChanged();
                }
                navigator.openRequested(host.isRelay());
            }
        }
    }

    void openStartupRequest(boolean restoring, long pairingDeadline) {
        String requested = connection.requestedDestination();
        if (OperationsDestinationState.PAIRING.equals(requested)
                || OperationsDestinationState.PAIRING.equals(navigator.destination())
                        && preferences.getPendingOperationsPairing() != null) {
            connection.requestDestination("");
            host.openPendingPairing(restoring, pairingDeadline);
        } else if (!preferences.hasOperationsProfile()) {
            host.showUnpaired();
        } else if (OperationsDestinationState.SETTINGS.equals(requested)
                || OperationsDestinationState.SETTINGS.equals(connection.restoredDestination())) {
            connection.requestDestination("");
            connection.restoreDestination("");
            try {
                connection.bind(preferences.activeOperationsProfile());
            } catch (Exception ignored) {
                connection.resetBinding();
            }
            host.openSettings();
        } else {
            host.openConnection();
        }
    }

    String attentionFocus() {
        return attentionFocus;
    }

    void setAttentionFocus(String focus) {
        attentionFocus = OperationsAttentionFocus.normalize(focus);
    }

    void restoreAttentionFocus(String focus) {
        if (attentionFocus.isEmpty() && OperationsDestinationState.TRIAGE.equals(navigator.destination())) {
            setAttentionFocus(focus);
        }
    }

    void openFleetProblem(OperationsFleetOverview.Problem problem, String parent) {
        String destination = problem.destination();
        if (OperationsDestinationState.CONNECTION_CHECK.equals(destination)) {
            navigator.setDetailParent(parent);
        } else if (OperationsDestinationState.CONNECTIONS.equals(destination)) {
            navigator.setConnectionsParent(parent);
        }
        setAttentionFocus(OperationsAttentionFocus.fromWatchState(problem.watchState));
        switchProfile(problem.hostId, null, destination);
    }

    void switchProfile(String hostId, String expectedRevision, String destination) {
        String safeDestination = OperationsWatchPolicy.normalizeDestination(destination);
        AppPreferences.TargetSelection result = preferences.selectOperationsTarget(hostId, expectedRevision);
        if (result == AppPreferences.TargetSelection.UNAVAILABLE) {
            message("这台电脑的配对资料不可用", Toast.LENGTH_LONG);
        } else if (result == AppPreferences.TargetSelection.CHANGED) {
            connection.requestDestination(safeDestination);
            host.resetBinding();
            OperationsWatchService.restartForProfileChange(activity);
            message("已切换当前运维电脑", Toast.LENGTH_SHORT);
            host.openConnection();
        } else if (OperationsDestinationState.TRIAGE.equals(safeDestination)) {
            connection.requestDestination(safeDestination);
            host.openConnection();
        } else if (OperationsDestinationState.isConnectionRecoveryDestination(safeDestination)) {
            connection.requestDestination(safeDestination);
            navigator.openRequestedRecovery();
        }
    }

    void startObserving() {
        stopObserving = preferences.observeOperationsProfiles(() -> main.post(onProfilesChanged));
        reconcile();
    }

    void stopObserving() {
        if (stopObserving != null) {
            stopObserving.run();
            stopObserving = null;
        }
        main.removeCallbacks(onProfilesChanged);
    }

    void reconcile() {
        if (stopObserving == null || activity.isFinishing() || activity.isDestroyed()) {
            return;
        }
        String visible = navigator.destination();
        boolean connectionPage = OperationsDestinationState.isConnectionRecoveryDestination(visible);
        String reopen = host.changedFeatureDestination();
        boolean changedConnection = (host.isConnectionVisible() || connectionPage || connection.hasForegroundAttempt())
                && connection.hasChangedTarget();
        if (reopen.isEmpty() && !changedConnection && !host.hasChangedDeviceHealthTarget()) {
            return;
        }
        if (preferences.hasOperationsProfile() && connection.requestedDestination().isEmpty()) {
            if (!reopen.isEmpty()) {
                connection.requestDestination(reopen);
            } else if (connectionPage) {
                connection.requestDestination(visible);
            }
        }
        reconnect();
    }

    void reconnect() {
        host.resetBinding();
        if (preferences.hasOperationsProfile()) {
            host.openConnection();
        } else {
            String hostId = preferences.getOperationsHostId();
            if (hostId.isEmpty()) {
                host.showUnpaired();
            } else {
                showRevoked(hostId);
            }
        }
    }

    void revoke(OperationsProfileRegistry.Profile target) {
        if (!preferences.revokeOperationsTarget(target.hostId, target.pairingRevision,
                () -> disposeRelayIdentity(target.hostId))) {
            reconnect();
            return;
        }
        OperationsWatchService.stopForProfileRemoval(activity, target.hostId);
        host.showRevoked(() -> removeProfile(target.hostId, target.pairingRevision));
    }

    void showRevoked(String hostId) {
        String revision = preferences.getStoredOperationsPairingRevision(hostId);
        if (preferences.getOperationsPairingRevision(hostId) != null) {
            reconnect();
            return;
        }
        host.showRevoked(() -> removeProfile(hostId, revision));
    }

    void removeProfile(String hostId, String expectedRevision) {
        AppPreferences.ProfileRemoval result = preferences.removeOperationsProfileIfCurrent(
                hostId, expectedRevision, () -> disposeIdentity(hostId));
        if (result == AppPreferences.ProfileRemoval.STALE) {
            message("这台电脑的配对资料已变化，请重新确认", Toast.LENGTH_LONG);
            return;
        }
        if (result == AppPreferences.ProfileRemoval.STORAGE_ERROR) {
            message("暂时无法移除这台电脑的配对资料，请稍后重试", Toast.LENGTH_LONG);
            return;
        }
        OperationsWatchService.stopForProfileRemoval(activity, hostId);
        host.onProfileRemoved();
        if (preferences.hasOperationsProfile()) {
            OperationsWatchService.start(activity);
            message("这台电脑的本机配对资料已移除，已切换到下一台电脑", Toast.LENGTH_LONG);
            host.openConnection();
        } else {
            message("本机配对资料已移除；电脑端仍可单独撤销设备", Toast.LENGTH_LONG);
            activity.finish();
        }
    }

    private void disposeIdentity(String hostId) {
        disposeRelayIdentity(hostId);
        try {
            new OperationsDeviceIdentity(hostId).delete();
        } catch (Exception ignored) {
        }
    }

    private void disposeRelayIdentity(String hostId) {
        try {
            host.clearSnapshotSecrets(hostId);
        } catch (RuntimeException ignored) {
        }
    }

    OperationsForegroundConnectionController.Binding currentActionTarget() {
        OperationsForegroundConnectionController.Binding target = connection.binding();
        if (isCurrent(target)) {
            return target;
        }
        cancelActionAfterChange();
        return null;
    }

    void runIfCurrent(OperationsForegroundConnectionController.Binding target, Runnable action) {
        if (isCurrent(target)) {
            action.run();
        } else {
            cancelActionAfterChange();
        }
    }

    void cancelActionAfterChange() {
        message("当前电脑已切换到 " + preferences.getActiveOperationsProfileLabel() + "，本次操作已取消", Toast.LENGTH_LONG);
        reconnect();
    }

    private boolean isCurrent(OperationsForegroundConnectionController.Binding target) {
        return target != null && target == connection.binding()
                && preferences.isActiveOperationsPairing(target.hostId, target.revision);
    }

    private void message(String message, int duration) {
        Toast.makeText(activity, message, duration).show();
    }

    interface Host {
        boolean isRelay();
        boolean isConnectionVisible();
        boolean hasChangedDeviceHealthTarget();
        String changedFeatureDestination();
        void resetBinding();
        void openConnection();
        void openSettings();
        void openPendingPairing(boolean restoring, long deadline);
        void onAttentionFocusChanged();
        void showRevoked(Runnable remove);
        void showUnpaired();
        void onProfileRemoved();
        void clearSnapshotSecrets(String hostId);
    }

    static final class IntentRequest {
        final boolean targetChanged;
        final boolean focusChanged;

        final boolean targetUnavailable;

        IntentRequest(boolean targetChanged, boolean focusChanged, boolean targetUnavailable) {
            this.targetChanged = targetChanged;
            this.focusChanged = focusChanged;
            this.targetUnavailable = targetUnavailable;
        }
    }
}
