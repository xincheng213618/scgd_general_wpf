package com.colorvision.xcviewer;

import android.app.NotificationManager;
import android.content.Context;
import android.content.ContextWrapper;

import androidx.test.ext.junit.runners.AndroidJUnit4;
import androidx.test.platform.app.InstrumentationRegistry;

import org.json.JSONObject;
import org.junit.Test;
import org.junit.runner.RunWith;

import java.lang.reflect.Method;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertTrue;
import static org.junit.Assume.assumeTrue;

@RunWith(AndroidJUnit4.class)
public final class OperationsRelayWatchInstrumentedTest {
    private static final String ACTIVE = "relay_watch_active";
    private static final String SECONDARY = "relay_watch_secondary";
    private static final String ATTENTION = OperationsWatchPolicy.ATTENTION_CRITICAL;

    @Test
    public void manualAndBackgroundChecksKeepEvidenceWhenFreshRelayOmitsMonitor() throws Exception {
        Context context = InstrumentationRegistry.getInstrumentation().getTargetContext();
        AppPreferences preferences = new AppPreferences(context);
        assumeTrue("Use an isolated emulator with no paired computers",
                preferences.getOperationsProfileCount() == 0);

        OperationsProfileMonitorProbe.Result earlier = OperationsProfileMonitorProbe.relayResult(
                new JSONObject("{\"host\":{\"snapshot\":{\"monitor\":{\"alerts\":{\"criticalCount\":2}}}}}"),
                true);
        OperationsProfileMonitorProbe.Result base = OperationsProfileMonitorProbe.relayResult(
                new JSONObject("{\"host\":{\"snapshot\":{\"status\":{}}}}"), true);
        assertEquals(ATTENTION, earlier.attentionKey);

        try {
            for (String hostId : new String[]{SECONDARY, ACTIVE}) {
                assertTrue(preferences.saveOperationsProfile(
                        "https://127.0.0.1:5443", "a".repeat(64), hostId));
                assertTrue(preferences.recordOperationsManualFleetCheck(
                        hostId, preferences.getOperationsPairingRevision(hostId),
                        earlier, System.currentTimeMillis() - 1_000L));
            }
            assertEquals(ACTIVE, preferences.getOperationsHostId());
            try {
                OperationsWatchService service = new OperationsWatchService();
                Method attach = ContextWrapper.class.getDeclaredMethod("attachBaseContext", Context.class);
                attach.setAccessible(true);
                attach.invoke(service, context);
                InstrumentationRegistry.getInstrumentation().runOnMainSync(() -> {
                    service.onCreate();
                    try {
                        var monitoring = OperationsWatchService.class.getDeclaredField("monitoring");
                        monitoring.setAccessible(true);
                        monitoring.set(service, true);
                        complete(service, "completeRemoteCheck", profile(preferences, ACTIVE), base);
                        complete(service, "completeSecondaryProfileCheck", profile(preferences, SECONDARY), base);
                    } catch (ReflectiveOperationException error) {
                        throw new AssertionError(error);
                    } finally {
                        service.onDestroy();
                    }
                });
                assertPreserved(preferences, ACTIVE, earlier);
                assertPreserved(preferences, SECONDARY, earlier);
                assertTrue(preferences.recordOperationsManualFleetCheck(
                        ACTIVE, preferences.getOperationsPairingRevision(ACTIVE),
                        base, System.currentTimeMillis()));
                assertPreserved(preferences, ACTIVE, earlier);
            } finally {
                context.getSystemService(NotificationManager.class).cancel(22023);
            }
        } finally {
            for (String hostId : new String[]{ACTIVE, SECONDARY}) {
                String revision = preferences.getOperationsPairingRevision(hostId);
                if (revision != null) {
                    preferences.removeOperationsProfileIfCurrent(hostId, revision, () -> { });
                }
            }
        }
    }

    private static OperationsProfileRegistry.Profile profile(AppPreferences preferences, String hostId) {
        return preferences.getOperationsProfiles().stream()
                .filter(profile -> hostId.equals(profile.hostId))
                .findFirst().orElseThrow(AssertionError::new);
    }

    private static void complete(OperationsWatchService service, String name,
            OperationsProfileRegistry.Profile profile, OperationsProfileMonitorProbe.Result result)
            throws ReflectiveOperationException {
        Method method = OperationsWatchService.class.getDeclaredMethod(name,
                OperationsProfileRegistry.Profile.class, OperationsProfileMonitorProbe.Result.class);
        method.setAccessible(true);
        method.invoke(service, profile, result);
    }

    private static void assertPreserved(AppPreferences preferences, String hostId,
            OperationsProfileMonitorProbe.Result earlier) {
        String history = profile(preferences, hostId).watchHistory;
        long now = System.currentTimeMillis();
        assertEquals(OperationsWatchHistory.STATE_REMOTE_MONITOR_UNAVAILABLE,
                OperationsBackgroundFleetPolicy.latestState(history, now));
        assertEquals(ATTENTION, OperationsWatchHistory.previousAttentionKey(history, now));
        assertEquals(earlier.evidence.revision,
                preferences.getOperationsWatchEvidence(hostId, ATTENTION).revision);
    }
}
