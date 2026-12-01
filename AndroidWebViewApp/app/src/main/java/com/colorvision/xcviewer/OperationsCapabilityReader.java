package com.colorvision.xcviewer;

import android.os.Handler;
import android.os.Looper;

import org.json.JSONObject;

import java.util.concurrent.Executor;

final class OperationsCapabilityReader {
    private final AppPreferences preferences;
    private final Executor network;
    private final Handler main = new Handler(Looper.getMainLooper());
    private Request dashboard;
    private Request detail;

    OperationsCapabilityReader(AppPreferences preferences, Executor network) {
        this.preferences = preferences;
        this.network = network;
    }

    void read(OperationsForegroundConnectionController.Binding target, String path,
            boolean dashboardRead, Reply reply) {
        Request request = new Request(target, dashboardRead, reply);
        if (dashboardRead) {
            dashboard = request;
        } else {
            detail = request;
        }
        network.execute(() -> {
            try {
                if (!isPaired(target)) {
                    throw new IllegalStateException("operations_profile_unavailable");
                }
                JSONObject data = target.direct.get(path);
                main.post(() -> deliver(request, data, null));
            } catch (Exception failure) {
                main.post(() -> deliver(request, null, failure));
            }
        });
    }

    void leavePage() {
        dashboard = null;
        detail = null;
    }

    private boolean isPaired(OperationsForegroundConnectionController.Binding target) {
        return target != null && preferences.isActiveOperationsPairing(target.hostId, target.revision);
    }

    private void deliver(Request request, JSONObject response, Exception failure) {
        if ((request.dashboardRead ? dashboard : detail) != request
                || (request.target != null && !isPaired(request.target))) {
            return;
        }
        if (request.dashboardRead) {
            dashboard = null;
        } else {
            detail = null;
        }
        request.reply.finish(response, failure);
    }

    interface Reply {
        void finish(JSONObject response, Exception failure);
    }

    private static final class Request {
        final OperationsForegroundConnectionController.Binding target;
        final boolean dashboardRead;
        final Reply reply;

        Request(OperationsForegroundConnectionController.Binding target, boolean dashboardRead, Reply reply) {
            this.target = target;
            this.dashboardRead = dashboardRead;
            this.reply = reply;
        }
    }
}
