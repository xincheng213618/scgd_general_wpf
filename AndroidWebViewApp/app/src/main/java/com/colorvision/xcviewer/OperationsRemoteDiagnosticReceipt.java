package com.colorvision.xcviewer;

import org.json.JSONObject;

final class OperationsRemoteDiagnosticReceipt {
    private static final String REVIEW_KIND = "diagnostics-request-review-v1";
    private static final String RESULT_KIND = "diagnostics-request-result-v1";

    private OperationsRemoteDiagnosticReceipt() {
    }

    static void validate(OperationsRemoteTaskReceipt receipt) {
        JSONObject evidence = receipt.evidence;
        boolean valid;
        switch (receipt.status) {
            case "awaiting_local_consent":
                valid = hasKind(evidence, REVIEW_KIND) || isLegacyReview(evidence);
                break;
            case "completed":
            case "failed":
                valid = hasKind(evidence, RESULT_KIND);
                break;
            case "rejected":
                // The desktop can reject an invalid intent before creating its local job.
                valid = hasKind(evidence, RESULT_KIND) || isRejectedIntent(evidence);
                break;
            default:
                return;
        }
        if (!valid) {
            throw new IllegalStateException("invalid_remote_diagnostic_receipt");
        }
    }

    static LocalJob readLocalJob(JSONObject response) {
        JSONObject data = response.optJSONObject("data");
        JSONObject job = data == null ? null : data.optJSONObject("job");
        JSONObject evidence = job == null ? null : job.optJSONObject("evidence");
        if (job == null || !"ops.diagnostics.bundle.create".equals(job.opt("capabilityId"))) {
            throw new IllegalStateException("invalid_local_diagnostic_job");
        }
        String jobId = job.optString("jobId", "");
        String bundleState = data.optString("bundleState", "");
        if (!(job.opt("jobId") instanceof String) || !OperationsRelayPolicy.isSafeIdentifier(jobId)) {
            throw new IllegalStateException("invalid_local_diagnostic_job");
        }
        switch (bundleState) {
            case "available":
                if (!"completed".equals(job.opt("status")) || evidence == null
                        || !Boolean.TRUE.equals(evidence.opt("available"))
                        || !"diagnostic-bundle-receipt".equals(evidence.opt("kind"))) {
                    throw new IllegalStateException("invalid_local_diagnostic_job");
                }
                break;
            case "expired":
            case "missing":
            case "not_ready":
            case "unavailable":
                break;
            default:
                throw new IllegalStateException("invalid_local_diagnostic_job");
        }
        return new LocalJob(jobId, bundleState);
    }

    private static boolean hasKind(JSONObject evidence, String expected) {
        return evidence != null && evidence.length() == 1 && expected.equals(evidence.opt("kind"));
    }

    private static boolean isLegacyReview(JSONObject evidence) {
        return evidence != null && evidence.length() == 1
                && evidence.opt("jobId") instanceof String
                && OperationsRelayPolicy.isSafeIdentifier(evidence.optString("jobId", ""));
    }

    private static boolean isRejectedIntent(JSONObject evidence) {
        return evidence != null && evidence.length() == 1
                && evidence.opt("error") instanceof String
                && OperationsRelayPolicy.isSafeIdentifier(evidence.optString("error", ""));
    }

    static final class LocalJob {
        final String jobId;
        final String bundleState;

        private LocalJob(String jobId, String bundleState) {
            this.jobId = jobId;
            this.bundleState = bundleState;
        }

        boolean isBundleAvailable() {
            return "available".equals(bundleState);
        }
    }
}
