package com.colorvision.xcviewer;

import android.os.Handler;
import android.os.Looper;

import org.json.JSONObject;

import java.util.concurrent.Executor;

final class OperationsSignedMonitorReader {
    private final AppPreferences preferences;
    private final Executor requests;
    private final Handler main = new Handler(Looper.getMainLooper());
    private Object latest;

    OperationsSignedMonitorReader(AppPreferences preferences, Executor requests) {
        this.preferences = preferences;
        this.requests = requests;
    }

    void read(OperationsForegroundConnectionController.Binding binding, Reply reply) {
        Object request = new Object();
        latest = request;
        requests.execute(() -> {
            try {
                if (!isPaired(binding)) {
                    return;
                }
                JSONObject snapshot = OperationsRemoteMonitorPresentation.forHost(
                        binding.relay.getSnapshot(), binding.hostId);
                JSONObject monitor = OperationsRemoteMonitorPresentation.monitor(snapshot);
                if (monitor == null) {
                    throw new IllegalStateException("remote_monitor_unavailable");
                }
                main.post(() -> finish(request, binding, reply, snapshot, monitor, null));
            } catch (Exception failure) {
                main.post(() -> finish(request, binding, reply, null, null, failure));
            }
        });
    }

    void leavePage() {
        latest = null;
    }

    private boolean isPaired(OperationsForegroundConnectionController.Binding binding) {
        return preferences.isActiveOperationsPairing(binding.hostId, binding.revision);
    }

    private void finish(Object request, OperationsForegroundConnectionController.Binding binding,
            Reply reply, JSONObject snapshot, JSONObject monitor, Exception failure) {
        if (latest == request && isPaired(binding)) {
            latest = null;
            reply.complete(snapshot, monitor, failure);
        }
    }

    interface Reply {
        void complete(JSONObject snapshot, JSONObject monitor, Exception failure);
    }
}
