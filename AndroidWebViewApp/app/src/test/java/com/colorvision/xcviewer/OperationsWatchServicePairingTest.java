package com.colorvision.xcviewer;

import org.junit.Test;

import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

public class OperationsWatchServicePairingTest {
    private static final String ENDPOINT = "https://127.0.0.1:9088";
    private static final String PIN = "a".repeat(64);

    @Test
    public void resultDoesNotCrossPairingsEvenWhenHostAndEndpointMatch() {
        OperationsProfileRegistry.State state = OperationsProfileRegistry.empty()
                .upsert(ENDPOINT, PIN, "host");
        OperationsProfileRegistry.Profile checked = state.active();

        assertTrue(OperationsWatchService.matchesCheckedPairing(
                checked, state.rename("host", "现场电脑").active()));
        assertFalse(OperationsWatchService.matchesCheckedPairing(
                checked, state.upsert(ENDPOINT, PIN, "host").active()));
        assertFalse(OperationsWatchService.matchesCheckedPairing(
                checked, state.revoke("host").active()));
        assertFalse(OperationsWatchService.matchesCheckedPairing(checked, null));
    }
}
