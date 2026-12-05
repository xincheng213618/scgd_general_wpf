package com.colorvision.xcviewer;

import android.os.Bundle;

import java.util.Map;

/** Owns route selection within the operations shell. Renderers provide the route entry points. */
final class OperationsShellNavigator {
    private static final String STATE_DESTINATION = "operations_destination";
    private static final String STATE_DETAIL_PARENT = "operations_detail_parent";
    private static final String LEGACY_STATE_RETURN_TO_TRIAGE = "operations_return_to_triage";
    private static final String LEGACY_STATE_RETURN_TO_TOOLBOX = "operations_return_to_toolbox";
    private static final String STATE_CONNECTIONS_PARENT = "operations_connections_parent";
    private static final String STATE_PAIRING_PARENT = "operations_pairing_parent";

    private final AppPreferences preferences;
    private final OperationsForegroundConnectionController connection;
    private final VisibilitySource visibility;
    private final Map<String, Runnable> routes;
    private final Runnable openConnection;
    private final Runnable showDashboardCanvas;
    private final Runnable returnFromPairing;
    private final Runnable animateDashboardBack;
    private String destination = OperationsDestinationState.OVERVIEW;
    private String detailParent = OperationsDestinationState.OVERVIEW;
    private String connectionsParent = OperationsDestinationState.OVERVIEW;
    private String pairingParent = OperationsDestinationState.OVERVIEW;

    OperationsShellNavigator(AppPreferences preferences, OperationsForegroundConnectionController connection,
            VisibilitySource visibility, Map<String, Runnable> routes, Runnable openConnection,
            Runnable showDashboardCanvas, Runnable returnFromPairing, Runnable animateDashboardBack) {
        this.preferences = preferences;
        this.connection = connection;
        this.visibility = visibility;
        this.routes = routes;
        this.openConnection = openConnection;
        this.showDashboardCanvas = showDashboardCanvas;
        this.returnFromPairing = returnFromPairing;
        this.animateDashboardBack = animateDashboardBack;
    }

    String destination() {
        return destination;
    }

    void setDestination(String destination) {
        this.destination = destination;
    }

    String detailParent() {
        return detailParent;
    }

    void setDetailParent(String detailParent) {
        this.detailParent = detailParent;
    }

    String connectionsParent() {
        return connectionsParent;
    }

    void setConnectionsParent(String connectionsParent) {
        this.connectionsParent = connectionsParent;
    }

    String pairingParent() {
        return pairingParent;
    }

    void setPairingParent(String pairingParent) {
        this.pairingParent = pairingParent;
    }

    void restoreState(Bundle state) {
        destination = OperationsDestinationState.normalize(state.getString(STATE_DESTINATION));
        detailParent = OperationsInPageNavigationPolicy.restoreDetailParent(state.getString(STATE_DETAIL_PARENT),
                state.getBoolean(LEGACY_STATE_RETURN_TO_TRIAGE, false),
                state.getBoolean(LEGACY_STATE_RETURN_TO_TOOLBOX, false));
        connectionsParent = OperationsInPageNavigationPolicy.normalizeConnectionsParent(
                state.getString(STATE_CONNECTIONS_PARENT));
        pairingParent = OperationsInPageNavigationPolicy.normalizeConnectionsParent(state.getString(STATE_PAIRING_PARENT));
    }

    void saveState(Bundle state) {
        state.putString(STATE_DESTINATION, OperationsDestinationState.normalize(destination));
        state.putString(STATE_DETAIL_PARENT, detailParent);
        state.putString(STATE_CONNECTIONS_PARENT, connectionsParent);
        state.putString(STATE_PAIRING_PARENT, pairingParent);
    }

    boolean selectTopLevel(String selected) {
        if (selected.isEmpty()) {
            return false;
        }
        if ((OperationsDestinationState.TRIAGE.equals(selected) || OperationsDestinationState.TOOLS.equals(selected))
                && !preferences.hasOperationsProfile()) {
            return false;
        }
        connectionsParent = OperationsDestinationState.OVERVIEW;
        return !OperationsDestinationState.SETTINGS.equals(selected) && connectForDestination(selected)
                || open(selected);
    }

    /** Returns true if reselection should scroll the currently visible page to the top. */
    boolean reselectTopLevel(String selected) {
        if (OperationsDestinationState.OVERVIEW.equals(selected)) {
            return !returnToOverview();
        }
        if (selected.equals(destination)) {
            return true;
        }
        if (OperationsDestinationState.SETTINGS.equals(selected)) {
            if (OperationsDestinationState.SETTINGS.equals(connectionsParent)) {
                returnToConnectionsParent();
            } else {
                open(selected);
            }
        } else if (!connectForDestination(selected)) {
            open(selected);
        }
        return false;
    }

    String selectedTopLevel() {
        if (isWithin(OperationsDestinationState.SETTINGS)) {
            return OperationsDestinationState.SETTINGS;
        }
        if (isWithin(OperationsDestinationState.TOOLS)) {
            return OperationsDestinationState.TOOLS;
        }
        return isWithin(OperationsDestinationState.TRIAGE)
                ? OperationsDestinationState.TRIAGE : OperationsDestinationState.OVERVIEW;
    }

    private boolean isWithin(String topLevel) {
        return topLevel.equals(destination) || topLevel.equals(detailParent) || topLevel.equals(connectionsParent);
    }

    private boolean connectForDestination(String selected) {
        OperationsForegroundConnectionController.Binding binding = connection.binding();
        if (connection.isReady() && binding != null && preferences.isActiveOperationsPairing(binding.hostId, binding.revision)
                && !OperationsDestinationState.SETTINGS.equals(destination)) {
            return false;
        }
        connection.restoreDestination("");
        connection.requestDestination(selected);
        openConnection.run();
        return true;
    }

    boolean back() {
        if (OperationsDestinationState.PAIRING.equals(destination)) {
            returnFromPairing.run();
            return true;
        }
        if (OperationsInPageNavigationPolicy.shouldReturnToStartDestination(destination)) {
            return open(OperationsDestinationState.OVERVIEW);
        }
        return navigateUp();
    }

    boolean showsNavigateUp() {
        Visibility state = visibility.get();
        return OperationsInPageNavigationPolicy.showsNavigateUp(preferences.hasOperationsProfile(),
                state.dashboardVisible, destination, detailParent, state.summary, state.recovery);
    }

    boolean navigateUp() {
        if (hasConnectionsParent()) {
            returnToConnectionsParent();
            return true;
        }
        if (!showsNavigateUp()) {
            return false;
        }
        Visibility state = visibility.get();
        String parent = OperationsInPageNavigationPolicy.activeParentDestination(
                destination, detailParent, state.summary, state.recovery);
        if (OperationsDestinationState.OVERVIEW.equals(parent)) {
            detailParent = OperationsDestinationState.OVERVIEW;
            animateDashboardBack.run();
        }
        return open(parent);
    }

    String navigateUpLabel() {
        if (hasConnectionsParent()) {
            return OperationsInPageNavigationPolicy.connectionsParentLabel(connectionsParent);
        }
        Visibility state = visibility.get();
        return OperationsInPageNavigationPolicy.navigateUpLabel(destination, detailParent, state.summary, state.recovery);
    }

    String detailBackLabel() {
        if (!hasConnectionsParent() && !OperationsDestinationState.OVERVIEW.equals(detailParent)) {
            return OperationsInPageNavigationPolicy.connectionsParentLabel(detailParent);
        }
        String label = navigateUpLabel();
        return label.isEmpty() ? "返回现场运维概览" : label;
    }

    void returnFromDetail() {
        Visibility state = visibility.get();
        if (OperationsInPageNavigationPolicy.shouldReturnToTriage(preferences.hasOperationsProfile(),
                state.dashboardVisible, state.summary, state.recovery, detailParent)) {
            open(OperationsDestinationState.TRIAGE);
        } else if (!navigateUp()) {
            open(OperationsDestinationState.OVERVIEW);
        }
    }

    boolean returnToOverview() {
        Visibility state = visibility.get();
        if (!OperationsInPageNavigationPolicy.shouldReturnToOverview(preferences.hasOperationsProfile(),
                state.dashboardVisible, state.summary, state.recovery)) {
            return false;
        }
        detailParent = OperationsDestinationState.OVERVIEW;
        return open(OperationsDestinationState.OVERVIEW);
    }

    private boolean hasConnectionsParent() {
        return OperationsInPageNavigationPolicy.shouldReturnToConnectionsParent(destination, connectionsParent);
    }

    private void returnToConnectionsParent() {
        open(OperationsInPageNavigationPolicy.normalizeConnectionsParent(connectionsParent));
        connectionsParent = OperationsDestinationState.OVERVIEW;
    }

    boolean restorePending(boolean directConnectionAvailable) {
        String restored = connection.consumeRestoredDestination();
        if (!OperationsDestinationState.shouldRestore(restored)
                || OperationsDestinationState.requiresDirectConnection(restored) && !directConnectionAvailable) {
            return false;
        }
        showDashboardCanvas.run();
        return open(restored);
    }

    boolean openRequested(boolean remoteDashboard) {
        String requested = connection.requestedDestination();
        if (requested.isEmpty() || !connection.isReady()
                || remoteDashboard && !OperationsDestinationState.isRemoteShellDestination(requested)) {
            return false;
        }
        connection.requestDestination("");
        if (OperationsDestinationState.OVERVIEW.equals(requested)
                && OperationsDestinationState.OVERVIEW.equals(destination) && visibility.get().summary) {
            return false;
        }
        switch (requested) {
            case OperationsDestinationState.OVERVIEW:
            case OperationsDestinationState.TRIAGE:
            case OperationsDestinationState.TOOLS:
            case OperationsDestinationState.SETTINGS:
            case OperationsDestinationState.CONNECTIONS:
            case OperationsDestinationState.CONNECTION_CHECK:
                return open(requested);
            default:
                return false;
        }
    }

    boolean openRequestedRecovery() {
        String requested = connection.requestedDestination();
        if (!OperationsDestinationState.isConnectionRecoveryDestination(requested)) {
            return false;
        }
        connection.requestDestination("");
        return open(requested);
    }

    private boolean open(String destination) {
        Runnable route = routes.get(destination);
        if (route == null) {
            return false;
        }
        route.run();
        return true;
    }

    interface VisibilitySource {
        Visibility get();
    }

    static final class Visibility {
        final boolean dashboardVisible;
        final boolean summary;
        final boolean recovery;

        Visibility(boolean dashboardVisible, boolean summary, boolean recovery) {
            this.dashboardVisible = dashboardVisible;
            this.summary = summary;
            this.recovery = recovery;
        }
    }
}
