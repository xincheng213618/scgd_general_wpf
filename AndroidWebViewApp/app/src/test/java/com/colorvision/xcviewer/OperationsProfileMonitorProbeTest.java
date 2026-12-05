package com.colorvision.xcviewer;

import org.json.JSONObject;
import org.junit.Test;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

public class OperationsProfileMonitorProbeTest {
    private static final long NOW = 2_000_000_000_000L;

    @Test
    public void freshBasicRelaySnapshotLeavesEarlierAttentionApplicable() throws Exception {
        JSONObject base = new JSONObject("{\"host\":{\"snapshot\":{\"status\":{}}}}");
        OperationsProfileMonitorProbe.Result result = OperationsProfileMonitorProbe.relayResult(base, true);
        assertTrue(result.reachable);
        assertFalse(result.revoked);
        assertEquals(OperationsWatchHistory.STATE_REMOTE_MONITOR_UNAVAILABLE, result.state);
        assertTrue(OperationsWatchHistory.isOnlineState(result.state));
        assertTrue(OperationsWatchHistory.isMonitorUnavailable(result.state));
        assertEquals("远程中继在线 · 暂无诊断摘要", OperationsWatchHistory.label(result.state));

        String attention = OperationsWatchPolicy.ATTENTION_CRITICAL;
        String history = OperationsWatchHistory.transition("",
                OperationsWatchHistory.attentionState(attention), NOW - 1_000L).serializedHistory;
        history = OperationsWatchHistory.transition(history, result.state, NOW).serializedHistory;
        assertEquals(attention, OperationsWatchHistory.previousAttentionKey(history, NOW));
        OperationsProfileRegistry.State profiles = OperationsProfileRegistry.empty()
                .upsert("https://127.0.0.1:5443", "a".repeat(64), "profile")
                .updateWatchHistory("profile", history, NOW);
        assertEquals("摘要不可用 1", OperationsFleetOverview.assess(profiles.profiles, NOW).summary);
    }

    @Test
    public void fullFreshSnapshotAndStaleSnapshotRetainTheirSeparateStates() throws Exception {
        JSONObject snapshot = new JSONObject(
                "{\"host\":{\"snapshot\":{\"monitor\":{\"alerts\":{\"criticalCount\":2}}}}}");
        OperationsProfileMonitorProbe.Result fresh = OperationsProfileMonitorProbe.relayResult(snapshot, true);
        assertEquals(OperationsWatchPolicy.ATTENTION_CRITICAL, fresh.attentionKey);
        assertEquals(OperationsWatchHistory.attentionState(fresh.attentionKey), fresh.state);
        OperationsProfileMonitorProbe.Result stale = OperationsProfileMonitorProbe.relayResult(snapshot, false);
        assertEquals(OperationsWatchHistory.STATE_REMOTE_WAITING, stale.state);
        assertEquals("", stale.attentionKey);
    }
}
