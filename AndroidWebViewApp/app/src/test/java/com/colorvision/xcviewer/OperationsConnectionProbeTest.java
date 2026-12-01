package com.colorvision.xcviewer;

import org.json.JSONObject;
import org.junit.Test;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertNotNull;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertSame;

public final class OperationsConnectionProbeTest {
    private static final long NOW = 2_000_000_000_000L;

    @Test
    public void freshRelayWinsOnlyWhenPreferred() throws Exception {
        JSONObject relay = relayResponse(NOW / 1_000L - 10L);
        JSONObject direct = directResponse();
        OperationsConnectionProbe.Result preferredRelay = OperationsConnectionProbe.run(
                true, () -> { throw new AssertionError("unexpected direct call"); },
                () -> relay, () -> NOW);
        assertEquals(OperationsConnectionProbe.Channel.RELAY_FRESH, preferredRelay.channel);
        assertSame(relay, preferredRelay.relayResponse);
        assertNull(preferredRelay.directResponse);

        OperationsConnectionProbe.Result preferredDirect = OperationsConnectionProbe.run(
                false, () -> direct, () -> { throw new AssertionError("unexpected relay call"); },
                () -> NOW);
        assertEquals(OperationsConnectionProbe.Channel.DIRECT, preferredDirect.channel);
        assertSame(direct, preferredDirect.directResponse);
    }

    @Test
    public void staleRelayOnlyWinsWhenDirectIsUnavailable() throws Exception {
        JSONObject stale = relayResponse(NOW / 1_000L - 181L);
        JSONObject direct = directResponse();
        OperationsConnectionProbe.Result fallbackToDirect = OperationsConnectionProbe.run(
                true, () -> direct, () -> stale, () -> NOW);
        assertEquals(OperationsConnectionProbe.Channel.DIRECT, fallbackToDirect.channel);
        assertSame(direct, fallbackToDirect.directResponse);

        IllegalStateException offline = new IllegalStateException("timeout");
        for (boolean relayFirst : new boolean[]{true, false}) {
            OperationsConnectionProbe.Result degraded = OperationsConnectionProbe.run(
                    relayFirst, () -> { throw offline; }, () -> stale, () -> NOW);
            assertEquals(OperationsConnectionProbe.Channel.RELAY_STALE, degraded.channel);
            assertSame(stale, degraded.relayResponse);
            assertSame(offline, degraded.directFailure);
        }
    }

    @Test
    public void relayDenialAlwaysLeavesDirectAuthorityIntact() throws Exception {
        // A relay-sourced 401 must not become authoritative even if its shape changes.
        OperationsApiClient.ResponseException relayDenial =
                new OperationsApiClient.ResponseException(401, "unknown_or_revoked_device");
        OperationsConnectionProbe.Result direct = OperationsConnectionProbe.run(
                true, OperationsConnectionProbeTest::directResponse,
                () -> { throw relayDenial; }, () -> NOW);
        assertEquals(OperationsConnectionProbe.Channel.DIRECT, direct.channel);
        assertSame(relayDenial, direct.relayFailure);

        OperationsConnectionProbe.Result unavailable = OperationsConnectionProbe.run(
                false, () -> { throw new IllegalStateException("offline"); },
                () -> { throw relayDenial; }, () -> NOW);
        assertEquals(OperationsConnectionProbe.Channel.UNAVAILABLE, unavailable.channel);
        assertSame(relayDenial, unavailable.relayFailure);
    }

    @Test
    public void onlyExactPinnedDirect401IsRevocation() throws Exception {
        JSONObject stale = relayResponse(NOW / 1_000L - 181L);
        OperationsApiClient.ResponseException directDenial =
                new OperationsApiClient.ResponseException(401, "unknown_or_revoked_device");
        OperationsConnectionProbe.Result revoked = OperationsConnectionProbe.run(
                true, () -> { throw directDenial; }, () -> stale, () -> NOW);
        assertEquals(OperationsConnectionProbe.Channel.REVOKED, revoked.channel);
        assertSame(directDenial, revoked.directFailure);
        assertNull(revoked.relayResponse);

        Exception[] recoverable = new Exception[]{
                new OperationsApiClient.ResponseException(403, "unknown_or_revoked_device"),
                new OperationsApiClient.ResponseException(401, "other_unknown_or_revoked_device"),
                new OperationsApiClient.ResponseException(401, "invalid_request_signature"),
                new IllegalStateException("unknown_or_revoked_device")};
        for (Exception failure : recoverable) {
            OperationsConnectionProbe.Result degraded = OperationsConnectionProbe.run(
                    false, () -> { throw failure; }, () -> stale, () -> NOW);
            assertEquals(OperationsConnectionProbe.Channel.RELAY_STALE, degraded.channel);
            assertSame(failure, degraded.directFailure);
        }
    }

    @Test
    public void missingPayloadsAndImpossibleRelayTimesAreFailures() throws Exception {
        for (JSONObject invalidRelay : new JSONObject[]{new JSONObject(),
                relayResponse(NOW / 1_000L + 126L), relayResponse(Long.MAX_VALUE)}) {
            OperationsConnectionProbe.Result result = OperationsConnectionProbe.run(
                    false, JSONObject::new, () -> invalidRelay, () -> NOW);
            assertEquals(OperationsConnectionProbe.Channel.UNAVAILABLE, result.channel);
            assertNotNull(result.directFailure);
            assertNotNull(result.relayFailure);
        }
    }

    private static JSONObject directResponse() throws Exception {
        return new JSONObject().put("data", new JSONObject());
    }

    private static JSONObject relayResponse(long signedAt) throws Exception {
        return new JSONObject().put("host", new JSONObject()
                .put("hostId", "test_host").put("signedAt", signedAt)
                .put("snapshot", new JSONObject()));
    }
}
