package com.colorvision.xcviewer;

import org.json.JSONObject;

/** Reads monitor data when available and proves direct connectivity for status-only profiles. */
final class OperationsDirectMonitorRead implements OperationsConnectionProbe.DirectRead {
    private final PathRead source;
    private boolean hasMonitor;

    OperationsDirectMonitorRead(PathRead source) {
        this.source = source;
    }

    @Override
    public JSONObject read() throws Exception {
        hasMonitor = false;
        try {
            JSONObject response = source.get("/ops/v1/monitor");
            hasMonitor = response != null && response.optJSONObject("data") != null;
            return response;
        } catch (OperationsApiClient.ResponseException ex) {
            if (ex.status == 403 && "scope_required".equals(ex.code)
                    || ex.status == 404 && ("endpoint_not_found".equals(ex.code)
                            || "http_404".equals(ex.code))) {
                return source.get("/ops/v1/snapshot");
            }
            throw ex;
        }
    }

    boolean hasMonitor() {
        return hasMonitor;
    }

    interface PathRead {
        JSONObject get(String path) throws Exception;
    }
}
