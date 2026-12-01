package com.colorvision.xcviewer;

import org.json.JSONObject;

/** Main-thread state for one visit to the problem center. */
final class OperationsProblemCenterState {
    private String hostId = "";
    private boolean relay;
    private JSONObject report;
    private String error;
    private Request pending;

    void enter(String hostId, boolean relay, JSONObject initialReport) {
        leave();
        this.hostId = hostId;
        this.relay = relay;
        report = initialReport;
    }

    boolean isFor(String hostId, boolean relay) {
        return OperationsTargetPolicy.isSameTarget(this.hostId, hostId) && this.relay == relay;
    }

    Request beginRefresh() {
        if (hostId.isEmpty() || pending != null) {
            return null;
        }
        error = null;
        pending = new Request(hostId, relay);
        return pending;
    }

    boolean finish(Request request, JSONObject report, String error) {
        if (pending == null || pending != request) {
            return false;
        }
        pending = null;
        this.error = error;
        if (report != null) {
            this.report = report;
        }
        return true;
    }

    void replaceReport(JSONObject report) {
        this.report = report;
        error = null;
        pending = null;
    }

    boolean isRefreshing() {
        return pending != null;
    }

    JSONObject report() {
        return report;
    }

    String error() {
        return error;
    }

    void leave() {
        hostId = "";
        report = null;
        error = null;
        pending = null;
    }

    static final class Request {
        final String hostId;
        final boolean relay;

        private Request(String hostId, boolean relay) {
            this.hostId = hostId;
            this.relay = relay;
        }
    }
}
