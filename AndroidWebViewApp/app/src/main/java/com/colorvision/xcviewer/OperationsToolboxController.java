package com.colorvision.xcviewer;

import android.os.Build;
import android.os.Handler;
import android.os.Looper;

import org.json.JSONObject;

import java.util.HashMap;
import java.util.Map;
import java.util.concurrent.Future;
import java.util.concurrent.ScheduledThreadPoolExecutor;

/** Owns the Toolbox page, the evidence it can display, and selection of enabled tools. */
final class OperationsToolboxController {
    private final AppPreferences preferences;
    private final Host host;
    private final Handler main = new Handler(Looper.getMainLooper());
    private final ScheduledThreadPoolExecutor worker = new ScheduledThreadPoolExecutor(2);
    private final Map<String, Runnable> directActions = new HashMap<>();
    private final Map<String, Runnable> relayActions = new HashMap<>();
    private Page page;

    OperationsToolboxController(AppPreferences preferences, Host host) {
        this.preferences = preferences;
        this.host = host;
        worker.setRemoveOnCancelPolicy(true);
    }

    void directAction(String id, Runnable run) {
        directActions.put(id, run);
    }

    void relayAction(String id, Runnable run) {
        relayActions.put(id, run);
    }

    void commonAction(String id, Runnable run) {
        directAction(id, run);
        relayAction(id, run);
    }

    void open(OperationsToolboxView view,
            OperationsForegroundConnectionController.Binding binding, boolean usesRelay,
            JSONObject verifiedSnapshot) {
        leave();
        if (binding == null) {
            host.targetChanged();
            return;
        }
        Page opening = new Page(view, binding, usesRelay);
        page = opening;
        if (!owns(opening)) {
            return;
        }
        opening.verifiedSnapshot = isForHost(opening, verifiedSnapshot) ? verifiedSnapshot : null;
        view.open(actionId -> select(opening, actionId),
                usesRelay ? null : () -> select(
                        opening, OperationsRemoteToolboxPresentation.ACTION_RECENT_REMOTE_TASK));
        if (usesRelay) {
            render(opening);
            host.refreshChanged();
        } else {
            read(opening, false);
        }
    }

    void leave() {
        if (page != null) {
            if (page.work != null) {
                page.work.cancel(true);
            }
            page = null;
        }
    }

    void close() {
        leave();
        worker.shutdownNow();
    }

    boolean hasChangedTarget() {
        return page != null && !isCurrentTarget(page);
    }

    boolean hasRefreshClient() {
        return page != null && (page.usesRelay ? page.binding.relay != null : page.binding.direct != null);
    }

    boolean isRefreshing() {
        return page != null && page.refreshing;
    }

    void refresh() {
        Page requested = page;
        if (requested != null && !requested.refreshing && owns(requested)) {
            read(requested, true);
        }
    }

    private void read(Page requested, boolean manual) {
        requested.refreshing = true;
        requested.error = null;
        if (!requested.usesRelay) {
            requested.capabilityCatalog = null;
            requested.monitor = null;
            render(requested);
        }
        if (manual) {
            requested.view.showRefresh(requested.usesRelay);
        }
        host.refreshChanged();
        requested.work = worker.submit(() -> {
            if (requested.usesRelay) {
                readRelay(requested);
            } else {
                readDirect(requested);
            }
        });
    }

    private void readDirect(Page requested) {
        OperationsDirectJobProtocol.Target target = new OperationsDirectJobProtocol.Target(
                preferences, requested.binding.direct, requested.binding.hostId, requested.binding.revision);
        JSONObject catalog = directPayload(target, "/ops/v1/capabilities");
        main.post(() -> {
            if (owns(requested)) {
                requested.capabilityCatalog = catalog;
                render(requested);
            }
        });
        if (Thread.currentThread().isInterrupted()) {
            return;
        }
        JSONObject monitor = directPayload(target, "/ops/v1/monitor");
        main.post(() -> {
            if (owns(requested)) {
                requested.monitor = monitor;
                finish(requested);
            }
        });
    }

    private static JSONObject directPayload(OperationsDirectJobProtocol.Target target, String path) {
        try {
            JSONObject response = target.get(path);
            JSONObject data = response.optJSONObject("data");
            return data == null ? response : data;
        } catch (Exception ignored) {
            // The presentation keeps tools closed when their capability or live state is unavailable.
            return null;
        }
    }

    private void readRelay(Page requested) {
        try {
            JSONObject snapshot = requested.binding.relay.getSnapshot();
            if (!isForHost(requested, snapshot)) {
                throw new IllegalStateException("relay_snapshot_host_mismatch");
            }
            main.post(() -> {
                if (owns(requested)) {
                    requested.verifiedSnapshot = snapshot;
                    finish(requested);
                    host.verifiedRelaySnapshot(snapshot, relayModel(requested).hostFresh);
                }
            });
        } catch (Exception failure) {
            main.post(() -> {
                if (owns(requested)) {
                    requested.error = failure;
                    finish(requested);
                }
            });
        }
    }

    private static boolean isForHost(Page requested, JSONObject snapshot) {
        JSONObject host = snapshot == null ? null : snapshot.optJSONObject("host");
        return host != null && requested.binding.hostId.equals(host.optString("hostId", ""));
    }

    private boolean owns(Page requested) {
        if (page != requested || requested.view.isClosing()) {
            return false;
        }
        if (isCurrentTarget(requested)) {
            return true;
        }
        leave();
        host.targetChanged();
        return false;
    }

    private boolean isCurrentTarget(Page requested) {
        return host.currentBinding() == requested.binding && preferences.isActiveOperationsPairing(
                requested.binding.hostId, requested.binding.revision);
    }

    private void finish(Page requested) {
        requested.refreshing = false;
        requested.work = null;
        requested.view.finishRefresh();
        render(requested);
        host.refreshChanged();
    }

    private void render(Page requested) {
        if (requested.usesRelay) {
            OperationsRemoteToolboxPresentation.ViewModel model = relayModel(requested);
            host.relayFreshnessChanged(model.hostFresh);
            String label = model.compactStateLabel;
            String summary = model.summary;
            if (requested.error != null) {
                label = "刷新未完成 · " + label;
                summary = OperationsErrorPresentation.readable(requested.error) + "\n\n" + summary;
            }
            requested.view.render(label, summary, withRecentActions(model.toolbox), false);
        } else {
            OperationsDirectToolboxPresentation.ViewModel model = directModel(requested);
            requested.view.render(model.stateLabel, model.summary,
                    withRecentActions(model.toolbox), host.hasRecentRemoteTask());
        }
    }

    private OperationsRemoteToolboxPresentation.ViewModel relayModel(Page requested) {
        return OperationsRemoteToolboxPresentation.from(
                requested.verifiedSnapshot, host.hasRecentRemoteTask(),
                Build.VERSION.SDK_INT, System.currentTimeMillis());
    }

    private static OperationsDirectToolboxPresentation.ViewModel directModel(Page requested) {
        return OperationsDirectToolboxPresentation.from(
                requested.monitor, requested.capabilityCatalog, requested.refreshing);
    }

    private OperationsToolboxPresentation.ViewModel withRecentActions(
            OperationsToolboxPresentation.ViewModel toolbox) {
        return OperationsToolboxPresentation.withRecentQuickActions(
                toolbox, preferences.getRecentOperationsToolboxActions());
    }

    private void select(Page requested, String actionId) {
        if (!owns(requested)) {
            return;
        }
        Map<String, Runnable> actions = requested.usesRelay ? relayActions : directActions;
        Runnable action = actions.get(actionId);
        if (action == null) {
            return;
        }
        OperationsToolboxPresentation.ViewModel model = requested.usesRelay
                ? relayModel(requested).toolbox : directModel(requested).toolbox;
        boolean opensLocalReceipt = !requested.usesRelay
                && OperationsRemoteToolboxPresentation.ACTION_RECENT_REMOTE_TASK.equals(actionId);
        boolean supported = requested.usesRelay
                ? OperationsRemoteToolboxPresentation.isSupportedAction(actionId)
                : OperationsToolboxPresentation.isSupportedAction(actionId);
        boolean available = opensLocalReceipt
                ? host.hasRecentRemoteTask()
                : supported && isEnabled(model, actionId);
        if (!available) {
            render(requested);
            return;
        }
        // The separate direct-side recent receipt button has never changed the quick-action history.
        if (!opensLocalReceipt) {
            preferences.recordOperationsToolboxAction(actionId);
            host.prepareToolNavigation();
        }
        action.run();
    }

    private static boolean isEnabled(OperationsToolboxPresentation.ViewModel model, String actionId) {
        for (OperationsToolboxPresentation.Section section : model.sections) {
            for (OperationsToolboxPresentation.Action action : section.actions) {
                if (action.enabled && actionId.equals(action.actionId)) {
                    return true;
                }
            }
        }
        return false;
    }

    interface Host {
        OperationsForegroundConnectionController.Binding currentBinding();

        boolean hasRecentRemoteTask();

        void prepareToolNavigation();

        void refreshChanged();

        void targetChanged();

        void relayFreshnessChanged(boolean fresh);

        void verifiedRelaySnapshot(JSONObject snapshot, boolean fresh);
    }

    private static final class Page {
        final OperationsToolboxView view;
        final OperationsForegroundConnectionController.Binding binding;
        final boolean usesRelay;
        Future<?> work;
        boolean refreshing;
        JSONObject capabilityCatalog;
        JSONObject monitor;
        JSONObject verifiedSnapshot;
        Exception error;

        Page(OperationsToolboxView view,
                OperationsForegroundConnectionController.Binding binding, boolean usesRelay) {
            this.view = view;
            this.binding = binding;
            this.usesRelay = usesRelay;
        }
    }
}
