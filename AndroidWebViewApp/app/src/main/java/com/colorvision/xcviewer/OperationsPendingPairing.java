package com.colorvision.xcviewer;

import org.json.JSONException;
import org.json.JSONObject;

import java.net.URI;
import java.net.URISyntaxException;
import java.util.Locale;
import java.util.UUID;

/** The information needed to read an existing claim without retaining the QR credential. */
final class OperationsPendingPairing {
    private static final int VERSION = 1;
    private static final int MAXIMUM_SERIALIZED_CHARACTERS = 4_096;
    private static final long MAXIMUM_TIMESTAMP_MILLISECONDS = 253_402_300_799_999L;

    final String attemptId;
    final String hostId;
    final String endpoint;
    final String certificateSha256;
    final String pairingId;
    final String deviceId;
    final String deviceName;
    final long createdAtMilliseconds;
    final long qrExpiresAtMilliseconds;
    final boolean claimAcknowledged;
    final boolean claimRejected;
    final boolean paused;

    private OperationsPendingPairing(
            String attemptId, String hostId, String endpoint, String certificateSha256,
            String pairingId, String deviceId, String deviceName, long createdAtMilliseconds,
            long qrExpiresAtMilliseconds, boolean claimAcknowledged, boolean claimRejected, boolean paused) {
        if (!attemptId.matches("[0-9a-f]{32}") || !isSafeEndpoint(endpoint)
                || !OperationsRelayPolicy.isSafeIdentifier(hostId)
                || !certificateSha256.matches("[0-9a-f]{64}")
                || !pairingId.matches("[A-Fa-f0-9]{32}")
                || !OperationsRelayPolicy.isSafeIdentifier(deviceId) || deviceName.isEmpty()
                || deviceName.length() > 80 || containsControlCharacters(deviceName)
                || !isValidTimestamp(createdAtMilliseconds) || !isValidTimestamp(qrExpiresAtMilliseconds)) {
            throw new IllegalArgumentException("invalid_pending_operations_pairing");
        }
        this.attemptId = attemptId;
        this.hostId = hostId;
        this.endpoint = endpoint;
        this.certificateSha256 = certificateSha256;
        this.pairingId = pairingId;
        this.deviceId = deviceId;
        this.deviceName = deviceName;
        this.createdAtMilliseconds = createdAtMilliseconds;
        this.qrExpiresAtMilliseconds = qrExpiresAtMilliseconds;
        this.claimAcknowledged = claimAcknowledged;
        this.claimRejected = !claimAcknowledged && claimRejected;
        this.paused = paused;
    }

    static OperationsPendingPairing create(
            String hostId, String endpoint, String certificateSha256, String pairingId,
            String deviceId, String deviceName, long createdAtMilliseconds, long qrExpiresAtMilliseconds) {
        return new OperationsPendingPairing(
                UUID.randomUUID().toString().replace("-", ""), hostId, text(endpoint),
                text(certificateSha256).toLowerCase(Locale.ROOT), text(pairingId), deviceId,
                text(deviceName), createdAtMilliseconds, qrExpiresAtMilliseconds, false, false, false);
    }

    static OperationsPendingPairing parse(String value) {
        if (value == null || value.isEmpty() || value.length() > MAXIMUM_SERIALIZED_CHARACTERS) {
            return null;
        }
        try {
            JSONObject json = new JSONObject(value);
            if (json.optInt("version", 0) != VERSION) {
                return null;
            }
            return new OperationsPendingPairing(
                    json.optString("attemptId", ""), json.optString("hostId", ""),
                    json.optString("endpoint", ""), json.optString("certificateSha256", ""),
                    json.optString("pairingId", ""), json.optString("deviceId", ""),
                    json.optString("deviceName", ""), json.optLong("createdAt", 0L),
                    json.optLong("qrExpiresAt", 0L), json.optBoolean("claimAcknowledged", false),
                    json.optBoolean("claimRejected", false),
                    json.optBoolean("paused", false));
        } catch (JSONException | IllegalArgumentException ex) {
            return null;
        }
    }

    String serialize() {
        try {
            return new JSONObject().put("version", VERSION).put("attemptId", attemptId)
                    .put("hostId", hostId).put("endpoint", endpoint)
                    .put("certificateSha256", certificateSha256).put("pairingId", pairingId)
                    .put("deviceId", deviceId).put("deviceName", deviceName)
                    .put("createdAt", createdAtMilliseconds).put("qrExpiresAt", qrExpiresAtMilliseconds)
                    .put("claimAcknowledged", claimAcknowledged).put("claimRejected", claimRejected)
                    .put("paused", paused).toString();
        } catch (JSONException ex) {
            throw new IllegalStateException("pending_operations_pairing_not_serializable", ex);
        }
    }

    boolean sameAttempt(OperationsPendingPairing other) {
        return other != null && attemptId.equals(other.attemptId);
    }

    OperationsPendingPairing withState(boolean claimAcknowledged, boolean paused) {
        if (this.claimAcknowledged == claimAcknowledged && this.paused == paused) {
            return this;
        }
        return new OperationsPendingPairing(attemptId, hostId, endpoint, certificateSha256,
                pairingId, deviceId, deviceName, createdAtMilliseconds, qrExpiresAtMilliseconds,
                claimAcknowledged, claimRejected, paused);
    }

    OperationsPendingPairing withClaimRejected() {
        if (claimAcknowledged || claimRejected) {
            return this;
        }
        return new OperationsPendingPairing(attemptId, hostId, endpoint, certificateSha256,
                pairingId, deviceId, deviceName, createdAtMilliseconds, qrExpiresAtMilliseconds,
                false, true, paused);
    }

    private static boolean isSafeEndpoint(String value) {
        if (value.isEmpty() || value.length() > 2_048) {
            return false;
        }
        try {
            URI uri = new URI(value);
            int port = uri.getPort();
            String path = uri.getRawPath();
            return "https".equalsIgnoreCase(uri.getScheme()) && uri.getHost() != null
                    && uri.getRawUserInfo() == null && uri.getRawQuery() == null
                    && uri.getRawFragment() == null && path != null
                    && (path.isEmpty() || "/".equals(path))
                    && (port == -1 || (port > 0 && port <= 65_535));
        } catch (URISyntaxException ex) {
            return false;
        }
    }

    private static boolean isValidTimestamp(long value) {
        return value > 0L && value <= MAXIMUM_TIMESTAMP_MILLISECONDS;
    }

    private static boolean containsControlCharacters(String value) {
        for (int index = 0; index < value.length(); index++) {
            if (Character.isISOControl(value.charAt(index))) {
                return true;
            }
        }
        return false;
    }

    private static String text(String value) {
        return value == null ? "" : value.trim();
    }
}
