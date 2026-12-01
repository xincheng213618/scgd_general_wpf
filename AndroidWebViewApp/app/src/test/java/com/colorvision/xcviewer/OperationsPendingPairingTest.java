package com.colorvision.xcviewer;

import org.json.JSONObject;
import org.junit.Test;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNotNull;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertSame;
import static org.junit.Assert.assertThrows;
import static org.junit.Assert.assertTrue;

public final class OperationsPendingPairingTest {
    private static final String ENDPOINT = "https://192.0.2.12:5800";
    private static final String PIN = "A".repeat(64);
    private static final String PAIRING_ID = "1234567890abcdef1234567890abcdef";
    private static final long CREATED = 1_700_000_000_000L;
    private static final long QR_EXPIRES = CREATED + 120_000L;

    @Test
    public void roundTripRetainsStatusMetadataAndNoQrCredential() throws Exception {
        OperationsPendingPairing attempt = create(ENDPOINT, CREATED, QR_EXPIRES)
                .withState(true, true);

        String stored = attempt.serialize();
        JSONObject metadata = new JSONObject(stored);
        assertEquals(13, metadata.length());
        assertFalse(metadata.has("nonce"));
        assertFalse(metadata.has("rawQr"));
        assertFalse(metadata.has("payload"));

        OperationsPendingPairing resumed = OperationsPendingPairing.parse(stored);
        assertNotNull(resumed);
        assertTrue(attempt.sameAttempt(resumed));
        assertEquals(ENDPOINT, resumed.endpoint);
        assertEquals("a".repeat(64), resumed.certificateSha256);
        assertEquals(PAIRING_ID, resumed.pairingId);
        assertEquals("host_test", resumed.hostId);
        assertEquals("device_test", resumed.deviceId);
        assertEquals("ColorVision 测试手机", resumed.deviceName);
        assertEquals(CREATED, resumed.createdAtMilliseconds);
        assertEquals(QR_EXPIRES, resumed.qrExpiresAtMilliseconds);
        assertTrue(resumed.claimAcknowledged);
        assertFalse(resumed.claimRejected);
        assertTrue(resumed.paused);
    }

    @Test
    public void retryingAStatusCheckRetainsOwnerAndSeparateScansDoNotShareIt() {
        OperationsPendingPairing first = create(ENDPOINT, CREATED, QR_EXPIRES);
        OperationsPendingPairing paused = first.withState(false, true);
        OperationsPendingPairing rejected = OperationsPendingPairing.parse(
                paused.withClaimRejected().serialize());
        assertNotNull(rejected);
        assertTrue(rejected.claimRejected);
        OperationsPendingPairing acknowledged = rejected.withState(true, rejected.paused);
        OperationsPendingPairing replacement = create(ENDPOINT, CREATED, QR_EXPIRES);

        assertTrue(first.sameAttempt(paused));
        assertTrue(first.sameAttempt(acknowledged));
        assertTrue(acknowledged.paused);
        assertFalse(acknowledged.claimRejected);
        assertSame(acknowledged, acknowledged.withState(true, true));
        assertFalse(first.sameAttempt(replacement));
        assertFalse(replacement.sameAttempt(null));
    }

    @Test
    public void onlyBoundedPinnedHttpsOriginsAndTimestampsAreAccepted() {
        for (String badEndpoint : new String[]{"http://192.0.2.12:5800", "https://user@192.0.2.12",
                "https://192.0.2.12/path", "https://192.0.2.12?secret=qr", "https://192.0.2.12#qr",
                "https://192.0.2.12:99999"}) {
            assertThrows(IllegalArgumentException.class, () -> create(badEndpoint, CREATED, QR_EXPIRES));
        }
        assertThrows(IllegalArgumentException.class, () -> create(ENDPOINT, 0L, QR_EXPIRES));
        assertThrows(IllegalArgumentException.class, () -> create(ENDPOINT, CREATED, Long.MAX_VALUE));

        String valid = create(ENDPOINT, CREATED, QR_EXPIRES).serialize();
        assertNull(OperationsPendingPairing.parse(valid.replace("\"version\":1", "\"version\":2")));
        assertNull(OperationsPendingPairing.parse(valid.replace(PAIRING_ID, "wrong/pairing")));
        assertNull(OperationsPendingPairing.parse(" ".repeat(4_097)));
    }

    private static OperationsPendingPairing create(String endpoint, long created, long qrExpires) {
        return OperationsPendingPairing.create("host_test", endpoint, PIN, PAIRING_ID,
                "device_test", " ColorVision 测试手机 ", created, qrExpires);
    }
}
