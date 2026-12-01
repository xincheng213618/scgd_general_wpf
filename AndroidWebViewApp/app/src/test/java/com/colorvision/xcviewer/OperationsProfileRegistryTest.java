package com.colorvision.xcviewer;

import org.json.JSONArray;
import org.json.JSONObject;
import org.junit.Test;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNotEquals;
import static org.junit.Assert.assertNotNull;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertSame;
import static org.junit.Assert.assertThrows;
import static org.junit.Assert.assertTrue;

public class OperationsProfileRegistryTest {
    private static final String PIN = "a".repeat(64);

    @Test
    public void legacyProfileMigratesWithoutLosingIndependentState() {
        OperationsProfileRegistry.State migrated = OperationsProfileRegistry.fromLegacy(
                "https://192.168.1.20:5800",
                PIN,
                "host_1",
                OperationsConnectionPreference.RELAY,
                false,
                "history",
                "task_1",
                OperationsRelayPolicy.CAPABILITY_SHOW_WINDOW,
                "idem_1");

        OperationsProfileRegistry.State parsed = OperationsProfileRegistry.parse(
                OperationsProfileRegistry.serialize(migrated));
        OperationsProfileRegistry.Profile active = parsed.active();
        assertNotNull(active);
        assertEquals("host_1", active.hostId);
        assertEquals(OperationsConnectionPreference.RELAY, active.connectionPreference);
        assertEquals("history", active.watchHistory);
        OperationsProfileRegistry.RelayTask task = parsed.relayTask("host_1");
        assertNotNull(task);
        assertEquals("task_1", task.taskId);
        assertEquals(OperationsRelayPolicy.CAPABILITY_SHOW_WINDOW,
                task.capabilityId);
        assertEquals("idem_1", task.idempotencyKey);
        assertEquals(0L, task.submittedAtMilliseconds);
        assertEquals("", parsed.pairingRevision("host_1"));
        assertTrue(active.attentionNotificationsEnabled);
    }

    @Test
    public void perComputerAttentionPreferenceDefaultsOnAndRoundTripsIndependently() {
        OperationsProfileRegistry.State state = OperationsProfileRegistry.empty()
                .upsert("https://192.168.1.21:5800", PIN, "host_1")
                .updateWatchHistory("host_1", "history_1", 101L)
                .upsert("https://192.168.1.22:5800", "b".repeat(64), "host_2")
                .updateAttentionNotificationsEnabled("host_1", false);

        assertEquals(2, state.usableCount());
        assertEquals(1, state.attentionNotificationsEnabledCount());
        OperationsProfileRegistry.State parsed = OperationsProfileRegistry.parse(
                OperationsProfileRegistry.serialize(state));
        assertFalse(profile(parsed, "host_1").attentionNotificationsEnabled);
        assertTrue(profile(parsed, "host_2").attentionNotificationsEnabled);
        assertEquals("history_1", profile(parsed, "host_1").watchHistory);
        assertEquals(1, parsed.attentionNotificationsEnabledCount());

        OperationsProfileRegistry.State revoked = parsed.revoke("host_2");
        assertEquals(0, revoked.attentionNotificationsEnabledCount());
        assertTrue(profile(revoked, "host_2").attentionNotificationsEnabled);

        OperationsProfileRegistry.State mutedRevoked = parsed.revoke("host_1");
        assertFalse(profile(mutedRevoked, "host_1").attentionNotificationsEnabled);
    }

    @Test
    public void existingVersionOneRegistryWithoutReminderFieldMigratesEnabled() {
        String serialized = "{\"version\":1,\"activeHostId\":\"host_1\","
                + "\"profiles\":[{\"endpoint\":\"https://192.168.1.21:5800\","
                + "\"certificatePin\":\"" + PIN + "\",\"hostId\":\"host_1\"}]}";

        OperationsProfileRegistry.Profile profile =
                OperationsProfileRegistry.parse(serialized).active();

        assertNotNull(profile);
        assertTrue(profile.attentionNotificationsEnabled);
    }

    @Test
    public void switchingKeepsConnectionHistoryAndRecentTaskPerComputer() {
        OperationsProfileRegistry.State state = OperationsProfileRegistry.empty()
                .upsert("https://192.168.1.21:5800", PIN, "host_1")
                .updateConnectionPreference(OperationsConnectionPreference.RELAY)
                .updateWatchHistory("host_1", "history_1", 101L)
                .upsert("https://192.168.1.22:5800", "b".repeat(64), "host_2")
                .updateWatchHistory("host_2", "history_2", 202L);
        String firstPairing = state.pairingRevision("host_1");
        state = state.updateRelayTask("host_2", state.pairingRevision("host_2"),
                "task_2", OperationsRelayPolicy.CAPABILITY_MINIMIZE_WINDOW, "idem_2", 20L)
                .updateRelayTask("host_1", firstPairing,
                        "task_1", OperationsRelayPolicy.CAPABILITY_SHOW_WINDOW, "idem_1", 10L);
        state = OperationsProfileRegistry.parse(OperationsProfileRegistry.serialize(state));

        assertEquals("host_2", state.active().hostId);
        assertEquals(OperationsConnectionPreference.DIRECT,
                state.active().connectionPreference);
        assertEquals("history_2", state.active().watchHistory);
        assertEquals(202L, state.active().watchCheckedAt);
        assertEquals("task_2", state.relayTask("host_2").taskId);

        OperationsProfileRegistry.Profile first = state.select("host_1").active();
        assertEquals(OperationsConnectionPreference.RELAY, first.connectionPreference);
        assertEquals("history_1", first.watchHistory);
        assertEquals(101L, first.watchCheckedAt);
        assertEquals(firstPairing, state.pairingRevision("host_1"));
        OperationsProfileRegistry.RelayTask firstTask = state.relayTask("host_1");
        assertEquals("task_1", firstTask.taskId);
        assertEquals("idem_1", firstTask.idempotencyKey);
        assertEquals(10L, firstTask.submittedAtMilliseconds);
    }

    @Test
    public void removalAndRevocationSelectTheNextUsableComputer() {
        OperationsProfileRegistry.State state = OperationsProfileRegistry.empty()
                .upsert("https://192.168.1.21:5800", PIN, "host_1")
                .upsert("https://192.168.1.22:5800", "b".repeat(64), "host_2")
                .updateWatchHistory("host_2", "history_2", 303L);

        OperationsProfileRegistry.State revoked = state.revoke("host_2");
        assertEquals("host_1", revoked.activeHostId);
        assertEquals(1, revoked.usableCount());
        assertTrue(revoked.profiles.get(1).revoked);
        assertEquals(303L, revoked.profiles.get(1).watchCheckedAt);
        assertEquals("host_1", revoked.select("host_2").activeHostId);

        OperationsProfileRegistry.State removed = state.remove("host_2");
        assertEquals("host_1", removed.activeHostId);
        assertEquals(1, removed.profiles.size());
        assertTrue(removed.remove("host_1").profiles.isEmpty());
    }

    @Test
    public void fleetChecksUpdateInactiveComputerWithoutChangingTheTarget() {
        OperationsProfileRegistry.State state = OperationsProfileRegistry.empty()
                .upsert("https://192.168.1.21:5800", PIN, "host_1")
                .upsert("https://192.168.1.22:5800", "b".repeat(64), "host_2")
                .updateWatchHistory("host_1", "history_1", 404L);

        assertEquals("host_2", state.activeHostId);
        assertEquals(404L, state.select("host_1").active().watchCheckedAt);
        assertEquals(0L, state.active().watchCheckedAt);

        OperationsProfileRegistry.State revokedInactive = state.revoke("host_1");
        assertEquals("host_2", revokedInactive.activeHostId);
        assertTrue(revokedInactive.profiles.get(0).revoked);
    }

    @Test
    public void parserDropsInvalidAndDuplicateProfiles() throws Exception {
        JSONObject valid = profile("host_1", "https://192.168.1.21:5800", PIN);
        JSONObject duplicate = profile("host_1", "https://192.168.1.99:5800", PIN);
        JSONObject insecure = profile("host_2", "http://192.168.1.22:5800", PIN);
        JSONObject invalidPin = profile("host_3", "https://192.168.1.23:5800", "bad");
        String serialized = new JSONObject()
                .put("version", 1)
                .put("activeHostId", "missing")
                .put("profiles", new JSONArray()
                        .put(valid)
                        .put(duplicate)
                        .put(insecure)
                        .put(invalidPin))
                .toString();

        OperationsProfileRegistry.State parsed = OperationsProfileRegistry.parse(serialized);
        assertEquals(1, parsed.profiles.size());
        assertEquals("host_1", parsed.activeHostId);
        assertFalse(parsed.active().revoked);
    }

    @Test
    public void registryHasABoundedComputerCount() {
        OperationsProfileRegistry.State state = OperationsProfileRegistry.empty();
        for (int index = 1; index <= OperationsProfileRegistry.MAX_PROFILES; index++) {
            state = state.upsert(
                    "https://192.168.1." + (20 + index) + ":5800",
                    PIN,
                    "host_" + index);
        }
        assertEquals(OperationsProfileRegistry.MAX_PROFILES, state.profiles.size());
        OperationsProfileRegistry.State full = state;
        assertThrows(IllegalStateException.class, () -> full.upsert(
                "https://192.168.1.99:5800", PIN, "host_7"));
    }

    @Test
    public void invalidReceiptDoesNotClobberAnExistingTask() {
        OperationsProfileRegistry.State state = OperationsProfileRegistry.empty()
                .upsert("https://192.168.1.21:5800", PIN, "host_1");
        String pairing = state.pairingRevision("host_1");
        state = state.updateRelayTask("host_1", pairing,
                "task_1", OperationsRelayPolicy.CAPABILITY_SHOW_WINDOW, "idem_1", 10L);

        assertSame(state, state.updateRelayTask("host_1", pairing,
                "../../task", "arbitrary.command", "idem", 20L));
        assertEquals("task_1", state.relayTask("host_1").taskId);
    }

    @Test
    public void lateReceiptCannotAttachToRevokedRemovedOrRepairedComputer() {
        String endpoint = "https://192.168.1.21:5800";
        OperationsProfileRegistry.State state = OperationsProfileRegistry.empty()
                .upsert(endpoint, PIN, "host_1");
        String original = state.pairingRevision("host_1");
        state = state.updateRelayTask("host_1", original, "task_1",
                OperationsRelayPolicy.CAPABILITY_SHOW_WINDOW, "idem_1", 1L);

        OperationsProfileRegistry.State revoked = state.revoke("host_1");
        OperationsProfileRegistry.State removed = state.remove("host_1");
        OperationsProfileRegistry.State repaired = removed.upsert(endpoint, PIN, "host_1");
        assertNotEquals(original, repaired.pairingRevision("host_1"));
        for (OperationsProfileRegistry.State unavailable : new OperationsProfileRegistry.State[]{
                revoked, removed, repaired}) {
            assertNull(unavailable.relayTask("host_1"));
            assertSame(unavailable, unavailable.updateRelayTask("host_1", original,
                    "task_2", OperationsRelayPolicy.CAPABILITY_SHOW_WINDOW, "idem_2", 2L));
        }
    }

    @Test
    public void localLabelsAreBoundedAndStayWithTheirComputer() {
        OperationsProfileRegistry.State state = OperationsProfileRegistry.empty()
                .upsert("https://192.168.1.21:5800", PIN, "host_1")
                .rename("host_1", "  一号线\nAOI-ABCDEFGHIJKLMNOPQRST  ")
                .upsert("https://192.168.1.22:5800", "b".repeat(64), "host_2")
                .rename("host_2", "实验室");

        assertEquals("实验室", state.active().label);
        assertEquals("实验室", state.activeDisplayLabel());
        String firstLabel = state.select("host_1").active().label;
        assertFalse(firstLabel.contains("\n"));
        assertTrue(firstLabel.length() <= 20);
        assertEquals(firstLabel, OperationsProfileRegistry.parse(
                OperationsProfileRegistry.serialize(state)).select("host_1").active().label);
    }

    @Test
    public void unnamedComputersHaveStableLocalDisplayNames() {
        OperationsProfileRegistry.State state = OperationsProfileRegistry.empty()
                .upsert("https://192.168.1.21:5800", PIN, "host_1")
                .upsert("https://192.168.1.22:5800", "b".repeat(64), "host_2");

        assertEquals("电脑 2", state.activeDisplayLabel());
        assertEquals("电脑 1", state.displayLabel("host_1"));
        assertEquals("未选择", state.displayLabel("missing"));
    }

    private static JSONObject profile(String hostId, String endpoint, String pin) throws Exception {
        return new JSONObject()
                .put("hostId", hostId)
                .put("endpoint", endpoint)
                .put("certificatePin", pin)
                .put("connectionPreference", OperationsConnectionPreference.DIRECT)
                .put("revoked", false)
                .put("watchHistory", "")
                .put("relayTaskId", "")
                .put("relayTaskCapability", "")
                .put("relayTaskIdempotency", "");
    }

    private static OperationsProfileRegistry.Profile profile(
            OperationsProfileRegistry.State state, String hostId) {
        for (OperationsProfileRegistry.Profile profile : state.profiles) {
            if (hostId.equals(profile.hostId)) {
                return profile;
            }
        }
        throw new AssertionError("Missing profile: " + hostId);
    }
}
