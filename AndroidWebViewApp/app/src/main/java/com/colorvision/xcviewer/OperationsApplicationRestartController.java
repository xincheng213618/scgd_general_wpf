package com.colorvision.xcviewer;

import android.os.Handler;
import android.os.Looper;
import android.os.SystemClock;

import org.json.JSONArray;
import org.json.JSONObject;

import java.util.concurrent.ScheduledThreadPoolExecutor;

final class OperationsApplicationRestartController {
    private static final long POLL_INTERVAL_MILLISECONDS = 2_000L;
    private static final long TIMEOUT_MILLISECONDS = 90_000L;

    private final ScheduledThreadPoolExecutor worker = new ScheduledThreadPoolExecutor(1);
    private final Handler main = new Handler(Looper.getMainLooper());
    private final OperationsStatusPoller<Boolean> poller = new OperationsStatusPoller<>(
            worker, main::post, SystemClock::elapsedRealtime, POLL_INTERVAL_MILLISECONDS);
    private Attempt attempt;

    OperationsApplicationRestartController() {
        worker.setRemoveOnCancelPolicy(true);
    }

    boolean start(OperationsDirectJobProtocol.Target target, Listener listener) {
        if (attempt != null || !target.isCurrent()) {
            return false;
        }
        Attempt requested = new Attempt(target, listener);
        attempt = requested;
        worker.execute(() -> {
            try {
                String jobId = requestRestart(requested);
                main.post(() -> observe(requested, jobId));
            } catch (Exception failure) {
                main.post(() -> finish(requested, failure));
            }
        });
        return true;
    }

    void leavePage() {
        poller.stop();
        attempt = null;
    }

    void close() {
        leavePage();
        worker.shutdown();
    }

    private static String requestRestart(Attempt attempt) throws Exception {
        OperationsDirectJobProtocol.Target target = attempt.target;
        JSONObject snapshot = target.get("/ops/v1/snapshot").optJSONObject("data");
        attempt.previousUptimeSeconds = snapshot == null ? 0L : snapshot.optLong("uptimeSeconds", 0L);
        JSONObject flow = target.get("/ops/v1/flow/runtime").optJSONObject("data");
        if (flow == null || !flow.optBoolean("available", false)) {
            throw new IllegalStateException("application_restart_flow_status_unavailable");
        }
        if (flow.optBoolean("isActive", false)) {
            throw new IllegalStateException("application_restart_flow_active");
        }
        JSONObject job = OperationsDirectJobProtocol.createAndApprove(
                target, "ops.application.restart", "现场 ColorVision 应用恢复",
                new JSONObject(), "application_restart_job_missing", "已配对手机明确确认重启当前 ColorVision 应用");
        String jobId = job.optString("jobId", "");
        if (jobId.isEmpty()) {
            throw new IllegalStateException("application_restart_job_missing");
        }
        String status = job.optString("status", "");
        if (!"executing".equals(status) && !"completed".equals(status)) {
            throw new IllegalStateException("application_restart_not_scheduled");
        }
        return jobId;
    }

    private void observe(Attempt requested, String jobId) {
        if (!owns(requested)) {
            return;
        }
        poller.follow(() -> completed(requested, jobId), TIMEOUT_MILLISECONDS, Boolean.TRUE::equals,
                (complete, again, error) -> {
                    if (error != null || Boolean.TRUE.equals(complete)) {
                        finish(requested, error);
                    } else if (!again) {
                        finish(requested, new IllegalStateException("application_restart_reconnect_timeout"));
                    }
                });
    }

    private static boolean completed(Attempt attempt, String jobId) throws Exception {
        if (!attempt.target.isCurrent()) {
            throw new IllegalStateException("operations_target_changed");
        }
        try {
            JSONObject snapshot = attempt.target.get("/ops/v1/snapshot").optJSONObject("data");
            JSONObject jobs = attempt.target.get("/ops/v1/jobs").optJSONObject("data");
            JSONObject job = findJob(jobs, jobId);
            if (job == null) {
                throw new IllegalStateException("application_restart_job_missing");
            }
            String status = job.optString("status", "");
            if ("failed".equals(status) || "rejected".equals(status) || "rejected_local".equals(status)) {
                throw new IllegalStateException("application_restart_failed");
            }
            long uptime = snapshot == null ? Long.MAX_VALUE : snapshot.optLong("uptimeSeconds", Long.MAX_VALUE);
            boolean restarted = attempt.sawDisconnect || uptime < attempt.previousUptimeSeconds || uptime < 90L;
            return "completed".equals(status) && restarted;
        } catch (Exception error) {
            String code = error.getMessage();
            if (code != null && (code.startsWith("application_restart_")
                    || "operations_target_changed".equals(code))) {
                throw error;
            }
            attempt.sawDisconnect = true;
            return false;
        }
    }

    private static JSONObject findJob(JSONObject data, String jobId) {
        JSONArray jobs = data == null ? null : data.optJSONArray("jobs");
        if (jobs == null) {
            return null;
        }
        for (int index = 0; index < jobs.length(); index++) {
            JSONObject job = jobs.optJSONObject(index);
            if (job != null && jobId.equals(job.optString("jobId", ""))) {
                return job;
            }
        }
        return null;
    }

    private boolean owns(Attempt requested) {
        return attempt == requested && requested.target.isCurrent();
    }

    private void finish(Attempt requested, Exception failure) {
        if (attempt != requested) {
            return;
        }
        boolean current = owns(requested);
        leavePage();
        if (current) {
            requested.listener.finished(failure);
        }
    }

    interface Listener {
        void finished(Exception failure);
    }

    private static final class Attempt {
        final OperationsDirectJobProtocol.Target target;
        final Listener listener;
        long previousUptimeSeconds;
        boolean sawDisconnect;

        Attempt(OperationsDirectJobProtocol.Target target, Listener listener) {
            this.target = target;
            this.listener = listener;
        }
    }
}
