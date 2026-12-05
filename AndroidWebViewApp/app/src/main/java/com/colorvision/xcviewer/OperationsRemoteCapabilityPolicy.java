package com.colorvision.xcviewer;

import org.json.JSONArray;
import org.json.JSONObject;

final class OperationsRemoteCapabilityPolicy {
    private final JSONObject host;
    private final JSONObject flow;
    private final JSONObject mqtt;
    final boolean fresh;

    OperationsRemoteCapabilityPolicy(JSONObject response, long nowMilliseconds) {
        host = response == null ? null : response.optJSONObject("host");
        JSONObject snapshot = host == null ? null : host.optJSONObject("snapshot");
        JSONObject monitor = snapshot == null ? null : snapshot.optJSONObject("monitor");
        flow = monitor == null ? null : monitor.optJSONObject("flow");
        mqtt = monitor == null ? null : monitor.optJSONObject("mqttService");
        fresh = host != null && OperationsRelayPolicy.isHostFresh(host.optLong("signedAt", 0L), nowMilliseconds);
    }

    boolean allows(String capability, int androidSdk) {
        if (!OperationsRelayPolicy.isAllowedTaskCapability(capability) || !declares(capability)) {
            return false;
        }
        if (OperationsRelayPolicy.CAPABILITY_REQUEST_DIAGNOSTICS.equals(capability)) {
            return true;
        }
        if (!fresh) {
            return false;
        }
        boolean flowAvailable = flow != null && flow.optBoolean("available", false);
        boolean flowActive = flowAvailable && flow.optBoolean("isActive", false);
        switch (capability) {
            case OperationsRelayPolicy.CAPABILITY_CAPTURE_WINDOW_SNAPSHOT:
                return OperationsRelayPolicy.canCaptureWindowSnapshot(true, true, androidSdk);
            case OperationsRelayPolicy.CAPABILITY_READ_FAILURE_EVIDENCE:
                return OperationsRelayPolicy.canReadFailureEvidence(true, true);
            case OperationsRelayPolicy.CAPABILITY_CANCEL_FLOW:
                return flowActive && flow.optBoolean("cancelAvailable", false);
            case OperationsRelayPolicy.CAPABILITY_RESTART_MQTT:
                return OperationsRelayPolicy.canRestartMqttService(
                        true, true, flowAvailable, flowActive,
                        mqtt != null && mqtt.optBoolean("available", false),
                        mqtt == null ? "unknown" : mqtt.optString("status", "unknown"),
                        mqtt != null && mqtt.optBoolean("maintenanceSupported", false));
            case OperationsRelayPolicy.CAPABILITY_RESTART_APPLICATION:
                return flowAvailable && !flowActive;
            default:
                return true;
        }
    }

    private boolean declares(String capability) {
        JSONArray advertised = host == null ? null : host.optJSONArray("capabilities");
        if (advertised == null) {
            return false;
        }
        for (int index = 0; index < advertised.length(); index++) {
            if (capability.equals(advertised.optString(index))) {
                return true;
            }
        }
        return false;
    }
}
