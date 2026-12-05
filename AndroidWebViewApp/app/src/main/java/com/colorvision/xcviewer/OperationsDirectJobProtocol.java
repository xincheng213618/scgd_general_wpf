package com.colorvision.xcviewer;

import org.json.JSONObject;

final class OperationsDirectJobProtocol {
    private static final String PATH_JOBS = "/ops/v1/jobs";

    private OperationsDirectJobProtocol() {
    }

    static JSONObject createAndApprove(Target target, String capabilityId, String reason,
            JSONObject input, String missingJobCode, String approvalReason) throws Exception {
        JSONObject body = new JSONObject();
        body.put("capabilityId", capabilityId);
        body.put("reason", reason);
        body.put("input", input);
        JSONObject created = job(target.post(PATH_JOBS, body));
        String jobId = created == null ? "" : created.optString("jobId", "");
        if (jobId.isEmpty()) {
            throw new IllegalStateException(missingJobCode);
        }
        JSONObject approval = new JSONObject();
        approval.put("approved", true);
        approval.put("reason", approvalReason);
        JSONObject completed = job(target.post(PATH_JOBS + "/" + jobId + "/decision", approval));
        if (completed == null) {
            throw new IllegalStateException(missingJobCode);
        }
        return completed;
    }

    private static JSONObject job(JSONObject response) {
        JSONObject data = response.optJSONObject("data");
        return data == null ? null : data.optJSONObject("job");
    }

    static final class Target {
        private final AppPreferences preferences;
        private final OperationsApiClient direct;
        private final String hostId;
        private final String pairingRevision;

        Target(AppPreferences preferences, OperationsApiClient direct, String hostId, String pairingRevision) {
            this.preferences = preferences;
            this.direct = direct;
            this.hostId = hostId;
            this.pairingRevision = pairingRevision;
        }

        boolean isCurrent() {
            return direct != null && preferences.isActiveOperationsPairing(hostId, pairingRevision);
        }

        JSONObject get(String path) throws Exception {
            requireCurrent();
            return direct.get(path);
        }

        JSONObject post(String path, JSONObject body) throws Exception {
            requireCurrent();
            return direct.post(path, body);
        }

        byte[] getBytes(String path, int maxBytes, String type, String errorPrefix) throws Exception {
            requireCurrent();
            return direct.getBytes(path, maxBytes, type, errorPrefix);
        }

        private void requireCurrent() {
            if (!isCurrent()) {
                throw new IllegalStateException("operations_target_changed");
            }
        }
    }
}
