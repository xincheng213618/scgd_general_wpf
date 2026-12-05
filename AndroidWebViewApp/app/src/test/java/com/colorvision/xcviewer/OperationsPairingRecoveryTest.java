package com.colorvision.xcviewer;

import org.json.JSONException;
import org.json.JSONObject;
import org.junit.Test;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertThrows;

public final class OperationsPairingRecoveryTest {
    private static final long QR_EXPIRES_AT = 160_000L;

    @Test
    public void missingWithoutAnAcknowledgementIsProvisionalWhileTheQrCanStillBeAccepted() {
        OperationsPendingPairing attempt = createAttempt();
        assertEquals(OperationsPairingRecovery.Status.CLAIM_UNCONFIRMED,
                OperationsPairingRecovery.missingStatus(attempt, QR_EXPIRES_AT - 1L));
        assertEquals(OperationsPairingRecovery.Status.MISSING,
                OperationsPairingRecovery.missingStatus(attempt, QR_EXPIRES_AT));
        assertEquals(OperationsPairingRecovery.Status.MISSING,
                OperationsPairingRecovery.missingStatus(attempt.withState(true, false),
                        QR_EXPIRES_AT - 1L));
        assertEquals(OperationsPairingRecovery.Status.CLAIM_NOT_ACCEPTED,
                OperationsPairingRecovery.missingStatus(attempt.withClaimRejected(),
                        QR_EXPIRES_AT - 1L));
    }

    @Test
    public void pausedOrCurrentlySubmittingDoesNotReadOverTheNetwork() throws Exception {
        OperationsPendingPairing attempt = createAttempt();
        OperationsPairingRecovery recovery = new OperationsPairingRecovery(attempt);
        assertEquals(OperationsPairingRecovery.Status.PAUSED,
                recovery.read(attempt.withState(false, true), true, QR_EXPIRES_AT));
        assertEquals(OperationsPairingRecovery.Status.SUBMITTING,
                recovery.read(attempt, true, QR_EXPIRES_AT));
    }

    @Test
    public void unexpectedResponseCannotAdvancePairing() throws JSONException {
        assertEquals(OperationsPairingRecovery.Status.PENDING,
                OperationsPairingRecovery.readStatus(response("pending")));
        assertEquals(OperationsPairingRecovery.Status.REJECTED,
                OperationsPairingRecovery.readStatus(response("rejected")));
        assertThrows(IllegalStateException.class,
                () -> OperationsPairingRecovery.readStatus(response("unknown")));
        assertThrows(IllegalStateException.class,
                () -> OperationsPairingRecovery.readStatus(new JSONObject()));
    }

    private static JSONObject response(String status) throws JSONException {
        return new JSONObject().put("data", new JSONObject().put("status", status));
    }

    private static OperationsPendingPairing createAttempt() {
        return OperationsPendingPairing.create("host", "https://192.0.2.1:8788",
                "0".repeat(64), "1".repeat(32), "device", "Phone",
                40_000L, QR_EXPIRES_AT);
    }
}
