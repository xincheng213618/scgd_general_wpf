package com.colorvision.xcviewer;

import org.json.JSONObject;
import org.junit.Test;

import java.util.ArrayList;
import java.util.List;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertSame;
import static org.junit.Assert.assertThrows;
import static org.junit.Assert.assertTrue;

public final class OperationsDirectMonitorReadTest {
    @Test
    public void usesLiveMonitorDirectlyWhenAuthorizedAndSupported() throws Exception {
        JSONObject monitor = response();
        OperationsDirectMonitorRead read = new OperationsDirectMonitorRead(path -> {
            assertEquals("/ops/v1/monitor", path);
            return monitor;
        });

        assertSame(monitor, read.read());
        assertTrue(read.hasMonitor());
    }

    @Test
    public void onlyKnownMonitorEntitlementAndAbsenceFallBackToStatus() throws Exception {
        JSONObject snapshot = response();
        for (OperationsApiClient.ResponseException denied : new OperationsApiClient.ResponseException[]{
                new OperationsApiClient.ResponseException(403, "scope_required"),
                new OperationsApiClient.ResponseException(404, "endpoint_not_found"),
                new OperationsApiClient.ResponseException(404, "http_404")}) {
            List<String> paths = new ArrayList<>();
            OperationsDirectMonitorRead read = new OperationsDirectMonitorRead(path -> {
                paths.add(path);
                if ("/ops/v1/monitor".equals(path)) {
                    throw denied;
                }
                return snapshot;
            });

            OperationsConnectionProbe.Result result = OperationsConnectionProbe.run(
                    false, read, () -> { throw new AssertionError("unexpected relay call"); },
                    () -> 2_000_000_000_000L);

            assertEquals(List.of("/ops/v1/monitor", "/ops/v1/snapshot"), paths);
            assertEquals(OperationsConnectionProbe.Channel.DIRECT, result.channel);
            assertSame(snapshot, result.directResponse);
            assertFalse(read.hasMonitor());
        }
    }

    @Test
    public void otherResponsesAreSurfacedAndDoNotReadSnapshot() {
        for (OperationsApiClient.ResponseException failure : new OperationsApiClient.ResponseException[]{
                new OperationsApiClient.ResponseException(401, "unknown_or_revoked_device"),
                new OperationsApiClient.ResponseException(401, "invalid_request_signature"),
                new OperationsApiClient.ResponseException(403, "another_scope_code"),
                new OperationsApiClient.ResponseException(404, "job_not_found"),
                new OperationsApiClient.ResponseException(503, "live_monitor_unavailable")}) {
            OperationsDirectMonitorRead read = new OperationsDirectMonitorRead(path -> {
                assertEquals("/ops/v1/monitor", path);
                throw failure;
            });
            assertSame(failure, assertThrows(OperationsApiClient.ResponseException.class, read::read));
            assertFalse(read.hasMonitor());
        }
    }

    @Test
    public void snapshotMustAuthenticateBeforeFallbackCanProveConnectivity() {
        OperationsApiClient.ResponseException revoked =
                new OperationsApiClient.ResponseException(401, "unknown_or_revoked_device");
        OperationsDirectMonitorRead read = new OperationsDirectMonitorRead(path -> {
            if ("/ops/v1/monitor".equals(path)) {
                throw new OperationsApiClient.ResponseException(403, "scope_required");
            }
            throw revoked;
        });

        OperationsConnectionProbe.Result result = OperationsConnectionProbe.run(
                false, read, () -> { throw new AssertionError("unexpected relay call"); },
                () -> 2_000_000_000_000L);

        assertEquals(OperationsConnectionProbe.Channel.REVOKED, result.channel);
        assertSame(revoked, result.directFailure);
        assertFalse(read.hasMonitor());
    }

    private static JSONObject response() throws Exception {
        return new JSONObject().put("data", new JSONObject());
    }
}
