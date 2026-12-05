package com.colorvision.xcviewer;

import org.json.JSONObject;

final class OperationsPairingRecovery {
    private final OperationsDeviceIdentity identity;
    private OperationsApiClient client;

    enum Status {
        SUBMITTING,
        PAUSED,
        CLAIM_UNCONFIRMED,
        PENDING,
        APPROVED,
        REJECTED,
        CLAIM_NOT_ACCEPTED,
        MISSING,
        IDENTITY_UNAVAILABLE;

        boolean stopsPolling() {
            return this == PAUSED || this == APPROVED || this == REJECTED
                    || this == CLAIM_NOT_ACCEPTED || this == MISSING
                    || this == IDENTITY_UNAVAILABLE;
        }
    }

    OperationsPairingRecovery(OperationsPendingPairing attempt) {
        identity = new OperationsDeviceIdentity(attempt.hostId);
    }

    Status read(
            OperationsPendingPairing attempt, boolean submitting, long nowMilliseconds)
            throws Exception {
        if (attempt.paused) {
            return Status.PAUSED;
        }
        if (submitting) {
            return Status.SUBMITTING;
        }
        if (client == null) {
            client = new OperationsApiClient(
                    attempt.endpoint, attempt.certificateSha256, attempt.deviceId, identity);
        }
        JSONObject response;
        try {
            response = client.pairingStatus(attempt.pairingId);
        } catch (IllegalStateException ex) {
            if ("pairing_claim_not_found".equals(ex.getMessage())) {
                return missingStatus(attempt, nowMilliseconds);
            }
            throw ex;
        }
        Status status = readStatus(response);
        if (status != Status.APPROVED) {
            return status;
        }
        // An approved status can outlive the desktop's device authorization.
        if (!identity.hasKeyPair()) {
            return Status.IDENTITY_UNAVAILABLE;
        }
        try {
            JSONObject snapshot = client.get("/ops/v1/snapshot");
            if (snapshot.optJSONObject("data") == null) {
                throw new IllegalStateException("invalid_pairing_status_response");
            }
        } catch (IllegalStateException ex) {
            if ("unknown_or_revoked_device".equals(ex.getMessage())
                    || "invalid_request_signature".equals(ex.getMessage())) {
                return Status.IDENTITY_UNAVAILABLE;
            }
            throw ex;
        }
        return Status.APPROVED;
    }

    static Status missingStatus(OperationsPendingPairing attempt, long nowMilliseconds) {
        if (attempt.claimRejected) {
            return Status.CLAIM_NOT_ACCEPTED;
        }
        return !attempt.claimAcknowledged && nowMilliseconds < attempt.qrExpiresAtMilliseconds
                ? Status.CLAIM_UNCONFIRMED : Status.MISSING;
    }

    static Status readStatus(JSONObject response) {
        JSONObject data = response.optJSONObject("data");
        String status = data == null ? "" : data.optString("status");
        switch (status) {
            case "pending":
                return Status.PENDING;
            case "approved":
                return Status.APPROVED;
            case "rejected":
                return Status.REJECTED;
            default:
                throw new IllegalStateException("invalid_pairing_status_response");
        }
    }
}
