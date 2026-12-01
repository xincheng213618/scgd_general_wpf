package com.colorvision.xcviewer;

import org.json.JSONArray;
import org.json.JSONObject;

/** Progress derived exclusively from receipts verified against the paired computer. */
final class OperationsRemoteTaskReceipt {
    private static final OperationsRemoteTaskReceipt NO_RECEIPT =
            new OperationsRemoteTaskReceipt("queued", null, 0L);

    final String status;
    final JSONObject evidence;
    final long signedAt;

    private OperationsRemoteTaskReceipt(String status, JSONObject evidence, long signedAt) {
        this.status = status;
        this.evidence = evidence;
        this.signedAt = signedAt;
    }

    static OperationsRemoteTaskReceipt fromVerifiedTask(JSONObject task) {
        JSONArray receipts = task == null ? null : task.optJSONArray("receipts");
        OperationsRemoteTaskReceipt selected = NO_RECEIPT;
        if (receipts == null) {
            return selected;
        }
        boolean conflict = false;
        for (int index = 0; index < receipts.length(); index++) {
            JSONObject receipt = receipts.optJSONObject(index);
            if (receipt == null) {
                continue;
            }
            String status = receipt.optString("status", "");
            JSONObject evidence = receipt.optJSONObject("evidence");
            long signedAt = receipt.optLong("signedAt", 0L);
            if (progress(status) > 0 && evidence != null && signedAt > 0L) {
                OperationsRemoteTaskReceipt candidate =
                        new OperationsRemoteTaskReceipt(status, evidence, signedAt);
                int order = candidate.compareProgress(selected);
                if (order > 0) {
                    selected = candidate;
                    conflict = false;
                } else if (order == 0 && selected.conflictsWith(candidate)) {
                    conflict = true;
                }
            }
        }
        if (conflict) {
            throw new IllegalStateException("conflicting_signed_task_receipts");
        }
        return selected;
    }

    OperationsRemoteTaskReceipt keepMostAdvanced(OperationsRemoteTaskReceipt incoming) {
        int order = incoming.compareProgress(this);
        if (order == 0 && conflictsWith(incoming)) {
            throw new IllegalStateException("conflicting_signed_task_receipts");
        }
        return order > 0 ? incoming : this;
    }

    boolean isTerminal() {
        return progress(status) == 4;
    }

    boolean stopsPolling() {
        return isTerminal() || "awaiting_local_consent".equals(status);
    }

    private int compareProgress(OperationsRemoteTaskReceipt other) {
        int byProgress = Integer.compare(progress(status), progress(other.status));
        return byProgress == 0 ? Long.compare(signedAt, other.signedAt) : byProgress;
    }

    private boolean conflictsWith(OperationsRemoteTaskReceipt other) {
        return isTerminal() && !status.equals(other.status);
    }

    private static int progress(String status) {
        switch (status) {
            case "received":
                return 1;
            case "accepted":
                return 2;
            case "awaiting_local_consent":
                return 3;
            case "completed":
            case "failed":
            case "rejected":
                return 4;
            default:
                return 0;
        }
    }
}
