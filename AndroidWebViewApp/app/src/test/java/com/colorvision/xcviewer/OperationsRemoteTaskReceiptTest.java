package com.colorvision.xcviewer;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertSame;
import static org.junit.Assert.assertThrows;
import static org.junit.Assert.assertTrue;

import org.json.JSONArray;
import org.json.JSONException;
import org.json.JSONObject;
import org.junit.Test;

public class OperationsRemoteTaskReceiptTest {
    @Test
    public void unsignedTaskMetadataAndUnrecognizedReceiptsDoNotEstablishProgress()
            throws JSONException {
        JSONObject task = task(receipt("expired", 9L), receipt("completed", 0L),
                new JSONObject().put("status", "completed").put("signedAt", 9L))
                .put("status", "completed").put("expiresAt", "2000-01-01T00:00:00Z");

        OperationsRemoteTaskReceipt selected = OperationsRemoteTaskReceipt.fromVerifiedTask(task);

        assertEquals("queued", selected.status);
        assertEquals(0L, selected.signedAt);
        assertNull(selected.evidence);
        assertFalse(selected.stopsPolling());
    }

    @Test
    public void terminalReceiptWinsOverProgressRegardlessOfRelayOrder() throws JSONException {
        JSONObject completed = receipt("completed", 7L);
        JSONObject evidence = completed.getJSONObject("evidence").put("kind", "result");
        JSONObject accepted = receipt("accepted", 9L);

        OperationsRemoteTaskReceipt selected = OperationsRemoteTaskReceipt.fromVerifiedTask(
                task(completed, accepted, receipt("received", 8L)));
        OperationsRemoteTaskReceipt reordered = OperationsRemoteTaskReceipt.fromVerifiedTask(
                task(accepted, completed));

        assertEquals("completed", selected.status);
        assertEquals(7L, selected.signedAt);
        assertSame(evidence, selected.evidence);
        assertSame(evidence, reordered.evidence);
        assertTrue(selected.isTerminal());
        assertTrue(selected.stopsPolling());
    }

    @Test
    public void signedProgressSurvivesMissingReceiptsAndAllowsFinalResultAfterConsent()
            throws JSONException {
        OperationsRemoteTaskReceipt accepted = parse("accepted", 1L);
        OperationsRemoteTaskReceipt consent = parse("awaiting_local_consent", 2L);
        OperationsRemoteTaskReceipt completed = parse("completed", 3L);

        assertSame(accepted, accepted.keepMostAdvanced(
                OperationsRemoteTaskReceipt.fromVerifiedTask(task())));
        assertSame(accepted, accepted.keepMostAdvanced(parse("received", 2L)));
        assertFalse(accepted.stopsPolling());
        assertSame(consent, accepted.keepMostAdvanced(consent));
        assertFalse(consent.isTerminal());
        assertTrue(consent.stopsPolling());
        assertSame(completed, consent.keepMostAdvanced(completed));
        assertSame(completed, completed.keepMostAdvanced(consent));
    }

    @Test
    public void conflictingLatestTerminalReceiptsDoNotUseUnsignedRelayOrder()
            throws JSONException {
        JSONObject completed = receipt("completed", 7L);
        JSONObject failed = receipt("failed", 7L);
        JSONObject later = receipt("rejected", 8L);

        assertThrows(IllegalStateException.class, () ->
                OperationsRemoteTaskReceipt.fromVerifiedTask(task(completed, failed)));
        assertThrows(IllegalStateException.class, () ->
                OperationsRemoteTaskReceipt.fromVerifiedTask(task(failed, completed)));
        assertEquals("rejected", OperationsRemoteTaskReceipt.fromVerifiedTask(
                task(completed, failed, later)).status);
    }

    private static OperationsRemoteTaskReceipt parse(String status, long signedAt)
            throws JSONException {
        return OperationsRemoteTaskReceipt.fromVerifiedTask(task(receipt(status, signedAt)));
    }

    private static JSONObject task(JSONObject... receipts) throws JSONException {
        JSONArray items = new JSONArray();
        for (JSONObject receipt : receipts) {
            items.put(receipt);
        }
        return new JSONObject().put("receipts", items);
    }

    private static JSONObject receipt(String status, long signedAt) throws JSONException {
        return new JSONObject().put("status", status).put("evidence", new JSONObject())
                .put("signedAt", signedAt);
    }
}
