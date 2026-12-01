package com.colorvision.xcviewer;

import org.json.JSONObject;

import java.io.File;
import java.util.Collections;
import java.util.HashMap;
import java.util.Map;
import java.util.Set;
import java.util.concurrent.ConcurrentHashMap;
import java.util.concurrent.Executor;
import java.util.concurrent.ScheduledExecutorService;

/** Owns the visible request and the receipt work for one activity. */
final class OperationsRemoteTaskController {
    private static final long POLL_INTERVAL_MILLISECONDS = 2_000L;
    private static final Set<String> SUBMITTING_HOSTS =
            Collections.newSetFromMap(new ConcurrentHashMap<>());

    private final AppPreferences preferences;
    private final ScheduledExecutorService worker;
    private final Executor ui;
    private final Host host;
    private final OperationsStatusPoller<OperationsRemoteTaskReceipt> poller;
    private final Map<String, Page> submissions = new HashMap<>();
    private Page current;
    private boolean started;

    OperationsRemoteTaskController(AppPreferences preferences, ScheduledExecutorService worker,
            Executor ui, OperationsStatusPoller.ElapsedClock elapsed, Host host) {
        this.preferences = preferences;
        this.worker = worker;
        this.ui = ui;
        this.host = host;
        poller = new OperationsStatusPoller<>(worker, ui, elapsed, POLL_INTERVAL_MILLISECONDS);
    }

    boolean submit(Page page, Payload payload) {
        if (!SUBMITTING_HOSTS.add(page.hostId)) {
            return false;
        }
        page.submitting = true;
        submissions.put(page.hostId, page);
        show(page, false);
        worker.execute(() -> submitRequest(page, payload));
        return true;
    }

    boolean reopenSubmission(String hostId) {
        Page page = submissions.get(hostId);
        if (page == null || !host.isTargetCurrent(page)) {
            return false;
        }
        show(page, true);
        return true;
    }

    boolean isSubmitting(String hostId) {
        return SUBMITTING_HOSTS.contains(hostId);
    }

    boolean hasRecentRequest(String hostId) {
        return isSubmitting(hostId) || preferences.getOperationsRelayTask(hostId) != null;
    }

    void openStoredRequest(Page page, OperationsProfileRegistry.RelayTask task) {
        page.task = task;
        page.reading = true;
        show(page, true);
        readReceipt(page, true);
    }

    private void show(Page page, boolean recentlyOpened) {
        // Navigation closes the previous page before this page starts owning reads.
        host.openPage(page, recentlyOpened);
        current = page;
        host.renderPage(page);
    }

    private void submitRequest(Page page, Payload payload) {
        OperationsProfileRegistry.RelayTask task = null;
        Exception error = null;
        boolean startedSubmission = false;
        try {
            JSONObject body = payload.create(page.hostId);
            if (!page.pairingRevision.equals(preferences.getOperationsPairingRevision(page.hostId))) {
                throw new IllegalStateException("relay_pairing_changed");
            }
            long submittedAt = System.currentTimeMillis();
            startedSubmission = true;
            JSONObject created = page.client.createTask(page.capabilityId, body);
            String taskId = created.optString("taskId", "");
            String idempotencyKey = created.optString("requestIdempotencyKey", "");
            if (!OperationsRelayPolicy.isSafeIdentifier(taskId)
                    || !OperationsRelayPolicy.isSafeIdentifier(idempotencyKey)) {
                throw new IllegalStateException("invalid_relay_task_response");
            }
            if (preferences.saveOperationsRelayTask(page.hostId, page.pairingRevision,
                    taskId, page.capabilityId, idempotencyKey, submittedAt)) {
                task = preferences.getOperationsRelayTask(page.hostId);
            }
        } catch (Exception ex) {
            error = ex;
        } finally {
            SUBMITTING_HOSTS.remove(page.hostId);
        }
        OperationsProfileRegistry.RelayTask savedTask = task;
        Exception submissionError = error;
        boolean outcomeMayBeUnknown = startedSubmission;
        ui.execute(() -> finishSubmission(page, savedTask, submissionError, outcomeMayBeUnknown));
    }

    private void finishSubmission(Page page, OperationsProfileRegistry.RelayTask task,
            Exception error, boolean outcomeMayBeUnknown) {
        if (submissions.get(page.hostId) == page) {
            submissions.remove(page.hostId);
        }
        page.submitting = false;
        page.task = task;
        if (!isCurrent(page)) {
            return;
        }
        if (task == null) {
            page.submissionOutcomeUnknown = outcomeMayBeUnknown;
            page.error = error;
            host.renderPage(page);
            return;
        }
        readReceipt(page, true);
    }

    void readReceipt(Page page, boolean follow) {
        if (!isCurrent(page) || page.task == null || page.downloading || page.manualRead) {
            return;
        }
        if (!started) {
            page.followOnResume = follow;
            return;
        }
        OperationsProfileRegistry.RelayTask task = page.task;
        page.reading = true;
        page.manualRead = !follow;
        if (follow) {
            page.pollingEnded = false;
        }
        page.error = null;
        host.renderPage(page);
        long waitMilliseconds = follow
                ? (OperationsRelayPolicy.remoteTaskPollingAttempts(page.capabilityId) - 1L)
                        * POLL_INTERVAL_MILLISECONDS
                : 0L;
        poller.follow(() -> {
            JSONObject response = page.client.getTask(task.taskId, task.idempotencyKey);
            JSONObject verifiedTask = response.optJSONObject("task");
            if (verifiedTask == null) {
                throw new IllegalStateException("invalid_relay_task_response");
            }
            return OperationsRemoteTaskReceipt.fromVerifiedTask(verifiedTask);
        }, waitMilliseconds, OperationsRemoteTaskReceipt::stopsPolling,
                (incoming, willPoll, error) -> finishReceipt(page, incoming, willPoll, error, follow));
    }

    private void finishReceipt(Page page, OperationsRemoteTaskReceipt incoming,
            boolean willPoll, Exception error, boolean follow) {
        if (!isCurrent(page)) {
            host.reconcileTarget();
            return;
        }
        page.reading = willPoll;
        page.manualRead = false;
        page.error = error;
        if (incoming != null) {
            try {
                applyReceipt(page, incoming);
            } catch (Exception ex) {
                poller.stop();
                page.reading = false;
                page.error = ex;
            }
        }
        if (page.receipt.stopsPolling()) {
            page.pollingEnded = false;
        } else if (follow && !page.reading && page.error == null) {
            page.pollingEnded = true;
        }
        host.renderPage(page);
    }

    private void applyReceipt(Page page, OperationsRemoteTaskReceipt incoming) throws Exception {
        OperationsRemoteTaskReceipt receipt = page.receipt.keepMostAdvanced(incoming);
        if (receipt == page.receipt) {
            return;
        }
        String formattedResult = "";
        OperationsRemoteWindowSnapshot.Receipt snapshot = null;
        if (OperationsRelayPolicy.CAPABILITY_READ_FAILURE_EVIDENCE.equals(page.capabilityId)) {
            if ("completed".equals(receipt.status)) {
                OperationsFailureEvidence.Snapshot evidence =
                        OperationsFailureEvidence.parseStrictReceipt(receipt.evidence);
                formattedResult = OperationsFailureEvidence.format(
                        evidence, OperationsTimeFormat.shortTime(evidence.latestEvidenceAt));
            } else if ("failed".equals(receipt.status)) {
                OperationsFailureEvidence.validateStrictErrorReceipt(receipt.evidence);
            }
        }
        if (OperationsRelayPolicy.CAPABILITY_CAPTURE_WINDOW_SNAPSHOT.equals(page.capabilityId)) {
            if ("completed".equals(receipt.status)) {
                snapshot = OperationsRemoteWindowSnapshot.parseCompletedReceipt(
                        receipt.evidence, System.currentTimeMillis());
            } else if ("failed".equals(receipt.status)) {
                OperationsRemoteWindowSnapshot.validateFailedReceipt(receipt.evidence);
            }
        }
        if (page.isDiagnostic()) {
            OperationsRemoteDiagnosticReceipt.validate(receipt);
            if (!"completed".equals(receipt.status)) {
                page.localDiagnosticJob = null;
                page.localDiagnosticError = "";
            }
        }
        page.receipt = receipt;
        page.formattedResult = formattedResult;
        page.snapshot = snapshot;
    }

    void readLocalDiagnostic(Page page) {
        if (!isCurrent(page) || !page.isCompletedDiagnostic()
                || page.readingLocalDiagnostic || page.downloading || page.directClient == null) {
            return;
        }
        String taskId = page.task.taskId;
        page.readingLocalDiagnostic = true;
        page.localDiagnosticJob = null;
        page.localDiagnosticError = "";
        host.renderPage(page);
        worker.execute(() -> {
            try {
                JSONObject response = page.directClient.get("/ops/v1/jobs/relay-diagnostics/" + taskId);
                OperationsRemoteDiagnosticReceipt.LocalJob job =
                        OperationsRemoteDiagnosticReceipt.readLocalJob(response);
                ui.execute(() -> finishLocalDiagnostic(page, job, ""));
            } catch (Exception ex) {
                ui.execute(() -> finishLocalDiagnostic(page, null,
                        "无法读取现场作业。请连接电脑所在的局域网后重试。\n"
                                + OperationsErrorPresentation.readable(ex)));
            }
        });
    }

    private void finishLocalDiagnostic(Page page,
            OperationsRemoteDiagnosticReceipt.LocalJob job, String error) {
        if (!isCurrent(page)) {
            return;
        }
        page.readingLocalDiagnostic = false;
        if (page.isCompletedDiagnostic()) {
            page.localDiagnosticJob = job;
            page.localDiagnosticError = error;
        }
        host.renderPage(page);
    }

    void confirmDiagnosticDownload(Page page) {
        OperationsRemoteDiagnosticReceipt.LocalJob job = page.localDiagnosticJob;
        if (isCurrent(page) && page.isCompletedDiagnostic() && job != null
                && job.isBundleAvailable() && !page.readingLocalDiagnostic && !page.downloading) {
            host.confirmDiagnosticDownload(() -> downloadDiagnostic(page, job));
        }
    }

    private void downloadDiagnostic(Page page, OperationsRemoteDiagnosticReceipt.LocalJob job) {
        if (!isCurrent(page) || !page.isCompletedDiagnostic() || page.localDiagnosticJob != job
                || page.downloading || page.directClient == null) {
            return;
        }
        page.downloading = true;
        page.localDiagnosticError = "";
        host.renderPage(page);
        worker.execute(() -> {
            try {
                File file = host.readDiagnosticFile(page.directClient, job.jobId);
                ui.execute(() -> finishDiagnosticDownload(page, file));
            } catch (Exception ex) {
                ui.execute(() -> failDiagnosticDownload(page, ex));
            }
        });
    }

    private void finishDiagnosticDownload(Page page, File file) {
        if (!isCurrent(page)) {
            file.delete();
            return;
        }
        page.downloading = false;
        host.renderPage(page);
        if (!host.isForeground()) {
            file.delete();
            return;
        }
        try {
            host.shareDiagnosticFile(file);
        } catch (Exception ex) {
            file.delete();
            failDiagnosticDownload(page, ex);
        }
    }

    private void failDiagnosticDownload(Page page, Exception ex) {
        if (!isCurrent(page)) {
            return;
        }
        page.downloading = false;
        if ("diagnostic_bundle_expired".equals(ex.getMessage())
                || "diagnostic_bundle_not_found".equals(ex.getMessage())) {
            page.localDiagnosticJob = null;
        }
        page.localDiagnosticError = OperationsErrorPresentation.readable(ex);
        host.renderPage(page);
    }

    OperationsRemoteWindowSnapshot.Receipt beginSnapshotDownload(Page page) {
        if (!isCurrent(page) || page.task == null || page.snapshot == null || page.downloading) {
            return null;
        }
        OperationsRemoteWindowSnapshot.Receipt receipt;
        try {
            receipt = OperationsRemoteWindowSnapshot.parseCompletedReceipt(
                    page.receipt.evidence, System.currentTimeMillis());
        } catch (Exception ex) {
            page.snapshot = null;
            page.error = ex;
            host.renderPage(page);
            return null;
        }
        poller.stop();
        page.reading = false;
        page.downloading = true;
        page.error = null;
        host.renderPage(page);
        return receipt;
    }

    void finishSnapshotDownload(Page page, Exception error) {
        if (isCurrent(page)) {
            page.downloading = false;
            page.error = error;
            host.renderPage(page);
        }
    }

    void onStart() {
        started = true;
    }

    void onResume() {
        Page page = current;
        if (page != null && page.followOnResume != null) {
            boolean follow = page.followOnResume;
            page.followOnResume = null;
            readReceipt(page, follow);
        }
    }

    void onStop() {
        started = false;
        if (current != null && current.reading) {
            poller.stop();
            current.followOnResume = !current.manualRead;
            current.reading = false;
            current.manualRead = false;
        }
    }

    void closePage() {
        poller.stop();
        current = null;
    }

    boolean isCurrent(Page page) {
        return current == page && host.isTargetCurrent(page);
    }

    boolean hasChangedTarget() {
        return current != null && !host.isTargetCurrent(current);
    }

    interface Payload {
        JSONObject create(String hostId) throws Exception;
    }

    interface Host {
        boolean isTargetCurrent(Page page);
        boolean isForeground();
        void openPage(Page page, boolean recentlyOpened);
        void renderPage(Page page);
        void reconcileTarget();
        void confirmDiagnosticDownload(Runnable action);
        File readDiagnosticFile(OperationsApiClient client, String jobId) throws Exception;
        void shareDiagnosticFile(File file);
    }

    static final class Page {
        final String hostId;
        final String pairingRevision;
        final String deviceId;
        final OperationsRelayApiClient client;
        final OperationsApiClient directClient;
        final String capabilityId;
        OperationsProfileRegistry.RelayTask task;
        OperationsRemoteTaskReceipt receipt = OperationsRemoteTaskReceipt.fromVerifiedTask(null);
        OperationsRemoteWindowSnapshot.Receipt snapshot;
        OperationsRemoteDiagnosticReceipt.LocalJob localDiagnosticJob;
        String localDiagnosticError = "";
        String formattedResult = "";
        Exception error;
        boolean submitting;
        boolean submissionOutcomeUnknown;
        boolean reading;
        boolean manualRead;
        boolean pollingEnded;
        boolean downloading;
        boolean readingLocalDiagnostic;
        Boolean followOnResume;

        Page(String hostId, String pairingRevision, String deviceId,
                OperationsRelayApiClient client, OperationsApiClient directClient, String capabilityId) {
            this.hostId = hostId;
            this.pairingRevision = pairingRevision;
            this.deviceId = deviceId;
            this.client = client;
            this.directClient = directClient;
            this.capabilityId = capabilityId;
        }

        boolean isDiagnostic() {
            return OperationsRelayPolicy.CAPABILITY_REQUEST_DIAGNOSTICS.equals(capabilityId);
        }

        boolean isCompletedDiagnostic() {
            return isDiagnostic() && task != null && "completed".equals(receipt.status);
        }
    }
}
