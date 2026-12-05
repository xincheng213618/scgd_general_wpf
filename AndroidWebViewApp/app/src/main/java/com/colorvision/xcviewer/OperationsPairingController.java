package com.colorvision.xcviewer;

import android.os.Build;
import android.os.Handler;
import android.os.Looper;
import android.os.SystemClock;

import java.util.ArrayList;
import java.util.Arrays;
import java.util.Collections;
import java.util.List;
import java.util.Set;
import java.util.concurrent.ConcurrentHashMap;
import java.util.concurrent.ScheduledThreadPoolExecutor;

final class OperationsPairingController {
    private static final Set<String> SUBMITTING_ATTEMPTS =
            Collections.newSetFromMap(new ConcurrentHashMap<>());

    private final AppPreferences preferences;
    private final Host host;
    private final OperationsPairingView view;
    private final Handler main = new Handler(Looper.getMainLooper());
    private final ScheduledThreadPoolExecutor worker = new ScheduledThreadPoolExecutor(2);
    private final OperationsStatusPoller<OperationsPairingRecovery.Status> poller =
            new OperationsStatusPoller<>(worker, main::post, SystemClock::elapsedRealtime,
                    PairingApprovalWaitPolicy.POLL_INTERVAL_MILLISECONDS);
    private final Runnable countdown = this::updateCountdown;
    private OperationsPendingPairing pageAttempt;
    private boolean resumed;
    private boolean waiting;
    private long deadline;

    OperationsPairingController(AppPreferences preferences, Host host, OperationsPairingView view) {
        this.preferences = preferences;
        this.host = host;
        this.view = view;
        worker.setRemoveOnCancelPolicy(true);
    }

    void begin(String rawPairing) {
        try {
            OperationsPairingPayload payload = OperationsPairingPayload.parse(rawPairing);
            OperationsPendingPairing previous = preferences.getPendingOperationsPairing();
            if (previous == null) {
                submitClaim(payload);
            } else if (previous.pairingId.equals(payload.pairingId)
                    && previous.hostId.equals(payload.hostId)
                    && previous.endpoint.equals(payload.endpoint)
                    && previous.certificateSha256.equals(payload.certificateSha256)) {
                openPending(false, 0L);
            } else {
                view.confirm("替换待确认配对？",
                        "扫描的新配对会替换本机待确认记录。已发送到原电脑的申请仍由原电脑管理。",
                        "继续原配对", () -> openPending(false, 0L),
                        "使用新的配对码", () -> submitClaim(payload));
            }
        } catch (Exception ex) {
            enterPage(null);
            showFailure(PairingFailurePresentation.reasonFor(ex));
        }
    }

    private void submitClaim(OperationsPairingPayload payload) {
        try {
            long now = System.currentTimeMillis();
            PairingQrExpiryPolicy.validate(payload.expiresAt, now);
            OperationsPendingPairing attempt = OperationsPendingPairing.create(
                    payload.hostId, payload.endpoint, payload.certificateSha256, payload.pairingId,
                    preferences.getOrCreateDeviceId(), deviceName(),
                    now, PairingQrExpiryPolicy.parse(payload.expiresAt));
            if (!preferences.beginPendingOperationsPairing(attempt)) {
                enterPage(null);
                showStorageError();
                return;
            }
            enterPage(attempt);
            deadline = PairingApprovalWaitPolicy.deadlineFrom(SystemClock.elapsedRealtime());
            showPage("安全配对", "正在提交设备证明",
                    "提交后请在电脑端的“局域网控制 → 设备管理”批准这台手机。",
                    Progress.SUBMITTING, returnAction());
            SUBMITTING_ATTEMPTS.add(attempt.attemptId);
            worker.execute(() -> sendClaim(payload, attempt));
        } catch (Exception ex) {
            enterPage(null);
            showFailure(PairingFailurePresentation.reasonFor(ex));
        }
    }

    private static String deviceName() {
        String name = (Build.MANUFACTURER + " " + Build.MODEL).replaceAll("\\p{Cntrl}", " ").trim();
        if (name.isEmpty()) {
            return "ColorVision Android";
        }
        if (name.length() > 80) {
            int end = Character.isHighSurrogate(name.charAt(79)) ? 79 : 80;
            return name.substring(0, end).trim();
        }
        return name;
    }

    private void sendClaim(OperationsPairingPayload payload, OperationsPendingPairing attempt) {
        Exception error = null;
        try {
            if (!preferences.isPendingOperationsPairing(attempt)) {
                return;
            }
            OperationsDeviceIdentity identity = new OperationsDeviceIdentity(attempt.hostId);
            OperationsApiClient client = new OperationsApiClient(
                    attempt.endpoint, attempt.certificateSha256, attempt.deviceId, identity);
            client.submitClaim(payload, attempt.deviceName);
            preferences.acknowledgePendingOperationsPairing(attempt);
        } catch (Exception ex) {
            if ("pairing_challenge_invalid_or_expired".equals(ex.getMessage())) {
                preferences.rejectPendingOperationsPairingClaim(attempt);
            }
            error = ex;
        } finally {
            SUBMITTING_ATTEMPTS.remove(attempt.attemptId);
        }
        Exception submissionError = error;
        main.post(() -> finishSubmission(attempt, submissionError));
    }

    private void finishSubmission(OperationsPendingPairing attempt, Exception error) {
        if (!isCurrent(attempt)) {
            return;
        }
        if (error != null && PairingFailurePresentation.SECURITY_REJECTED.equals(
                PairingFailurePresentation.reasonFor(error))) {
            finishPending(attempt, PairingFailurePresentation.SECURITY_REJECTED);
            return;
        }
        startApprovalChecks(attempt, PairingApprovalWaitPolicy.deadlineFrom(SystemClock.elapsedRealtime()));
    }

    void openPending(boolean restoring, long restoredDeadline) {
        OperationsPendingPairing attempt = preferences.getPendingOperationsPairing();
        enterPage(attempt);
        if (attempt == null) {
            showPage("安全配对", "当前没有待确认的配对",
                    "在电脑端打开“局域网控制”，生成配对码后用手机扫描。",
                    Progress.HIDDEN, Action.primary("扫描配对码", host::scan), returnAction());
            return;
        }
        long now = SystemClock.elapsedRealtime();
        if (attempt.paused || (restoring && restoredDeadline <= now)) {
            showPaused(attempt);
        } else {
            startApprovalChecks(attempt,
                    restoring ? restoredDeadline : PairingApprovalWaitPolicy.deadlineFrom(now));
        }
    }

    private void enterPage(OperationsPendingPairing attempt) {
        leavePage();
        host.enterPage();
        pageAttempt = attempt;
    }

    void leavePage() {
        stopWaiting();
        pageAttempt = null;
    }

    long deadline() {
        return deadline;
    }

    void onPause() {
        resumed = false;
        poller.stop();
        main.removeCallbacks(countdown);
    }

    void onResume() {
        resumed = true;
        if (waiting && pageAttempt != null) {
            updateCountdown();
            readApproval(pageAttempt);
        }
    }

    void close() {
        leavePage();
        // An already submitted claim can still acknowledge the saved attempt.
        worker.shutdown();
    }

    private boolean isCurrent(OperationsPendingPairing attempt) {
        return pageAttempt != null && pageAttempt.attemptId.equals(attempt.attemptId)
                && host.isPageVisible() && preferences.isPendingOperationsPairing(attempt);
    }

    private void startApprovalChecks(OperationsPendingPairing attempt, long deadline) {
        if (!isCurrent(attempt)) {
            return;
        }
        stopWaiting();
        waiting = true;
        this.deadline = deadline;
        showPage("批准这台手机", "", PairingApprovalPresentation.waitingDetails(attempt.deviceName),
                Progress.WAITING, Action.secondary(PairingApprovalPresentation.pauseAction(), () -> {
                    if (preferences.setPendingOperationsPairingPaused(attempt, true)) {
                        showPaused(attempt);
                    } else {
                        showStorageError();
                    }
                }), returnAction());
        updateCountdown();
        if (resumed) {
            readApproval(attempt);
        }
    }

    private void readApproval(OperationsPendingPairing attempt) {
        long remaining = PairingApprovalWaitPolicy.remainingMilliseconds(
                deadline, SystemClock.elapsedRealtime());
        if (remaining == 0L) {
            showPaused(attempt);
            return;
        }
        OperationsPairingRecovery recovery = new OperationsPairingRecovery(attempt);
        poller.follow(() -> {
            OperationsPendingPairing current = preferences.getPendingOperationsPairing();
            if (current == null || !current.attemptId.equals(attempt.attemptId)) {
                throw new IllegalStateException("pairing_attempt_changed");
            }
            return recovery.read(current,
                    SUBMITTING_ATTEMPTS.contains(attempt.attemptId), System.currentTimeMillis());
        }, remaining, OperationsPairingRecovery.Status::stopsPolling,
                (status, again, error) -> finishCheck(attempt, status, again, error));
    }

    private void finishCheck(OperationsPendingPairing attempt,
            OperationsPairingRecovery.Status status, boolean again, Exception error) {
        if (!isCurrent(attempt) || !resumed) {
            return;
        }
        if (error != null) {
            String reason = PairingFailurePresentation.reasonFor(error);
            boolean pinRejected = PairingFailurePresentation.SECURITY_REJECTED.equals(reason);
            String explanation = "request_time_out_of_range".equals(error.getMessage())
                    ? "手机与电脑的时间偏差过大。请开启系统自动校时，再继续检查。"
                    : PairingApprovalPresentation.networkFailureDetails(attempt.deviceName);
            showIdle(attempt, pinRejected ? PairingFailurePresentation.title(reason)
                            : PairingApprovalPresentation.networkFailureState(),
                    pinRejected ? PairingFailurePresentation.message(reason) : explanation);
            return;
        }
        switch (status) {
            case PAUSED:
                showPaused(attempt);
                return;
            case APPROVED:
                complete(attempt);
                return;
            case REJECTED:
                finishPending(attempt, PairingFailurePresentation.APPROVAL_REJECTED);
                return;
            case CLAIM_NOT_ACCEPTED:
                finishPending(attempt, PairingFailurePresentation.CLAIM_NOT_ACCEPTED);
                return;
            case IDENTITY_UNAVAILABLE:
                finishPending(attempt, PairingFailurePresentation.IDENTITY_UNAVAILABLE);
                return;
            case MISSING:
                finishPending(attempt, PairingFailurePresentation.CLAIM_NOT_FOUND);
                return;
            case PENDING:
                preferences.acknowledgePendingOperationsPairing(attempt);
                break;
            default:
                break;
        }
        if (!again) {
            if (status == OperationsPairingRecovery.Status.PENDING) {
                showPaused(attempt);
            } else {
                showIdle(attempt, "尚未确认电脑收到申请",
                        "可以继续查询原申请，或在电脑端生成新的配对码。");
            }
        }
    }

    private void complete(OperationsPendingPairing attempt) {
        boolean existingProfile = false;
        for (OperationsProfileRegistry.Profile profile : preferences.getOperationsProfiles()) {
            if (attempt.hostId.equals(profile.hostId)) {
                existingProfile = true;
                break;
            }
        }
        switch (preferences.completePendingOperationsPairing(attempt)) {
            case SAVED:
                leavePage();
                host.onPaired(existingProfile, attempt.hostId);
                break;
            case LIMIT_REACHED:
                showIdle(attempt, "已达到配对电脑上限",
                        "本机已保留这次申请。先在“电脑与连接”移除一台电脑，然后继续检查。");
                break;
            case STORAGE_ERROR:
                showStorageError();
                break;
            default:
                openPending(false, 0L);
                break;
        }
    }

    private void finishPending(OperationsPendingPairing attempt, String reason) {
        if (preferences.clearPendingOperationsPairing(attempt)) {
            pageAttempt = null;
            showFailure(reason);
        } else {
            showStorageError();
        }
    }

    private void updateCountdown() {
        main.removeCallbacks(countdown);
        if (!waiting) {
            return;
        }
        long now = SystemClock.elapsedRealtime();
        int remaining = PairingApprovalWaitPolicy.remainingSeconds(deadline, now);
        view.updateCountdown(PairingApprovalPresentation.waitingState(remaining),
                PairingApprovalWaitPolicy.elapsedProgress(deadline, now));
        if (resumed && remaining > 0) {
            main.postDelayed(countdown, 1_000L);
        }
    }

    private void stopWaiting() {
        waiting = false;
        deadline = 0L;
        poller.stop();
        main.removeCallbacks(countdown);
    }

    private void showPaused(OperationsPendingPairing attempt) {
        showIdle(attempt, PairingApprovalPresentation.pausedState(),
                PairingApprovalPresentation.timeoutDetails(attempt.deviceName));
    }

    private void showIdle(OperationsPendingPairing attempt, String status, String description) {
        stopWaiting();
        showPage("待确认配对", status, description, Progress.HIDDEN,
                Action.primary(PairingApprovalPresentation.retryAction(), () -> {
                    if (preferences.setPendingOperationsPairingPaused(attempt, false)) {
                        startApprovalChecks(attempt, PairingApprovalWaitPolicy.deadlineFrom(
                                SystemClock.elapsedRealtime()));
                    } else {
                        showStorageError();
                    }
                }),
                Action.secondary("扫描新的配对码", host::scan), returnAction(),
                Action.secondary("移除本机待确认记录", () -> view.confirm("移除待确认记录？",
                        "这里只移除手机上的记录。电脑端收到的申请仍由电脑管理。",
                        "取消", null, "移除", () -> {
                            if (preferences.clearPendingOperationsPairing(attempt)) {
                                returnFromPage();
                            } else {
                                showStorageError();
                            }
                        })));
    }

    private void showStorageError() {
        OperationsPendingPairing attempt = preferences.getPendingOperationsPairing();
        if (attempt != null && pageAttempt != null && pageAttempt.attemptId.equals(attempt.attemptId)) {
            showIdle(attempt, "暂时无法保存配对记录", "请检查手机存储空间，然后继续查询原申请。");
            return;
        }
        stopWaiting();
        List<Action> actions = new ArrayList<>();
        if (attempt != null) {
            actions.add(Action.primary("继续原配对", () -> openPending(false, 0L)));
        }
        actions.add(Action.secondary("扫描配对码", host::scan));
        actions.add(returnAction());
        view.showPage("安全配对", "暂时无法保存配对记录", "请检查手机存储空间后重试。",
                Progress.HIDDEN, actions);
    }

    private void showFailure(String reason) {
        stopWaiting();
        boolean hasPending = preferences.getPendingOperationsPairing() != null;
        List<Action> actions = new ArrayList<>();
        actions.add(Action.standalone(PairingFailurePresentation.primaryAction(reason),
                PairingFailurePresentation.opensPairingHelp(reason) ? host::showHelp : host::scan));
        if (hasPending) {
            actions.add(Action.primary("继续原配对", () -> openPending(false, 0L)));
        }
        actions.add(returnAction());
        view.showPage(PairingFailurePresentation.title(reason), PairingFailurePresentation.message(reason),
                hasPending ? "本机已保留原待确认配对。"
                        : PairingFailurePresentation.preservationNote(preferences.hasOperationsProfile()),
                Progress.HIDDEN, actions);
    }

    private Action returnAction() {
        return Action.secondary(host.returnLabel(), this::returnFromPage);
    }

    void returnFromPage() {
        leavePage();
        host.returnFromPage();
    }

    private void showPage(String title, String state, String details, Progress progress, Action... actions) {
        view.showPage(title, state, details, progress, Arrays.asList(actions));
    }

    interface Host {
        void enterPage();
        boolean isPageVisible();
        void scan();
        void showHelp();
        String returnLabel();
        void returnFromPage();
        void onPaired(boolean existingProfile, String hostId);
    }

    enum Progress { HIDDEN, SUBMITTING, WAITING }

    static final class Action {
        enum Style { SECONDARY, PRIMARY, STANDALONE }

        final String label;
        final Style style;
        final Runnable invoke;

        private Action(String label, Style style, Runnable invoke) {
            this.label = label;
            this.style = style;
            this.invoke = invoke;
        }

        static Action primary(String label, Runnable invoke) {
            return new Action(label, Style.PRIMARY, invoke);
        }

        static Action secondary(String label, Runnable invoke) {
            return new Action(label, Style.SECONDARY, invoke);
        }

        static Action standalone(String label, Runnable invoke) {
            return new Action(label, Style.STANDALONE, invoke);
        }
    }
}
