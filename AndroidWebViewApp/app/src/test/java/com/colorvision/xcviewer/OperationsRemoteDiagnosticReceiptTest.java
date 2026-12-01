package com.colorvision.xcviewer;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertThrows;
import static org.junit.Assert.assertTrue;

import org.json.JSONArray;
import org.json.JSONException;
import org.json.JSONObject;
import org.junit.Test;

public class OperationsRemoteDiagnosticReceiptTest {
    @Test
    public void waitingReceiptsAcceptNewMarkerAndPriorPairedJobLocator() throws JSONException {
        OperationsRemoteDiagnosticReceipt.validate(receipt("awaiting_local_consent",
                new JSONObject().put("kind", "diagnostics-request-review-v1")));
        OperationsRemoteDiagnosticReceipt.validate(receipt("awaiting_local_consent",
                new JSONObject().put("jobId", "prior-job")));
        assertThrows(IllegalStateException.class, () -> OperationsRemoteDiagnosticReceipt.validate(
                receipt("awaiting_local_consent", new JSONObject().put("jobId", "../../bad"))));
    }

    @Test
    public void generatedBundleRequiresBoundedSignedDiagnosticResultMarker() throws JSONException {
        JSONObject marker = new JSONObject().put("kind", "diagnostics-request-result-v1");
        OperationsRemoteDiagnosticReceipt.validate(receipt("completed", marker));
        OperationsRemoteDiagnosticReceipt.validate(receipt("failed", marker));
        OperationsRemoteDiagnosticReceipt.validate(receipt("rejected", marker));
        OperationsRemoteDiagnosticReceipt.validate(receipt("rejected",
                new JSONObject().put("error", "expired_task_envelope")));

        assertThrows(IllegalStateException.class, () -> OperationsRemoteDiagnosticReceipt.validate(
                receipt("completed", new JSONObject().put("jobId", "some-job"))));
        marker.put("bundleId", "private-lan-evidence");
        assertThrows(IllegalStateException.class, () -> OperationsRemoteDiagnosticReceipt.validate(
                receipt("completed", marker)));
    }

    @Test
    public void lanSummaryDistinguishesAvailableAndExpiredWithoutTrustingOldEvidenceFlag()
            throws JSONException {
        OperationsRemoteDiagnosticReceipt.LocalJob available =
                OperationsRemoteDiagnosticReceipt.readLocalJob(localJob("available", true));
        OperationsRemoteDiagnosticReceipt.LocalJob expired =
                OperationsRemoteDiagnosticReceipt.readLocalJob(localJob("expired", true));

        assertEquals("diag-job", available.jobId);
        assertTrue(available.isBundleAvailable());
        assertEquals("expired", expired.bundleState);
        assertFalse(expired.isBundleAvailable());
        assertThrows(IllegalStateException.class, () -> OperationsRemoteDiagnosticReceipt.readLocalJob(
                localJob("available", false)));
    }

    private static OperationsRemoteTaskReceipt receipt(String status, JSONObject evidence)
            throws JSONException {
        JSONObject source = new JSONObject().put("status", status)
                .put("signedAt", 1L).put("evidence", evidence);
        return OperationsRemoteTaskReceipt.fromVerifiedTask(
                new JSONObject().put("receipts", new JSONArray().put(source)));
    }

    private static JSONObject localJob(String bundleState, boolean evidenceAvailable)
            throws JSONException {
        JSONObject evidence = new JSONObject().put("available", evidenceAvailable)
                .put("kind", "diagnostic-bundle-receipt");
        JSONObject job = new JSONObject().put("jobId", "diag-job").put("status", "completed")
                .put("capabilityId", "ops.diagnostics.bundle.create").put("evidence", evidence);
        return new JSONObject().put("data",
                new JSONObject().put("job", job).put("bundleState", bundleState));
    }
}
